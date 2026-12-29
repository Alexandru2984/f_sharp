namespace FinanceAnomalyDetector

open System
open System.Security.Claims
open System.Threading
open Giraffe
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection

/// Sign-in, registration, sessions and passwords.
module AccountApi =
    open Http

    [<Literal>]
    let DeviceCookie = "__Host-FinanceDevice"

    let private provider (ctx: HttpContext) = ctx.RequestServices.GetRequiredService<IDataProtectionProvider>()
    let record (ctx: HttpContext) userId kind =
        Accounts.record userId kind (Security.describeClient (ctx.Request.Headers.UserAgent.ToString())) (Security.describeNetwork ctx.Connection.RemoteIpAddress) DateTime.UtcNow

    // ---- passwords ----

    /// Password hashing is deliberately slow; a few at a time keep the rest of
    /// the service responsive.
    let private hashing = new SemaphoreSlim(4, 4)

    let private hashed (work: unit -> 'T) = task {
        do! hashing.WaitAsync()
        try return work ()
        finally hashing.Release() |> ignore
    }

    /// Verified against when the account does not exist, so the response time
    /// does not reveal which usernames are registered.
    let private dummyHash = lazy (BCrypt.Net.BCrypt.HashPassword("finance-anomaly-detector-nonexistent-user"))

    let verifyPassword (user: User option) (password: string) = hashed (fun () ->
        match user with
        | Some user when not user.IsGuest -> BCrypt.Net.BCrypt.Verify(password, user.PasswordHash)
        | _ -> BCrypt.Net.BCrypt.Verify(password, dummyHash.Value) |> ignore; false)

    let hashPassword (password: string) = hashed (fun () -> BCrypt.Net.BCrypt.HashPassword(password))

    // ---- guessing limits ----

    let private attempts = Security.AttemptLimiter(10, TimeSpan.FromMinutes 15.0)
    let private deviceProtector (ctx: HttpContext) = (provider ctx).CreateProtector("Finance.Device.v1")

    /// A browser that signed in before has its own allowance. Strangers who use
    /// up the account's allowance therefore cannot lock its owner out.
    let private attemptKey (ctx: HttpContext) (username: string) =
        let name = username.ToLowerInvariant()
        let device =
            match ctx.Request.Cookies.TryGetValue DeviceCookie with
            | true, value when value.Length < 1024 ->
                try
                    let parts = (deviceProtector ctx).Unprotect(value).Split('|')
                    if parts.Length = 2 && parts[0] = name then Some parts[1] else None
                with :? System.Security.Cryptography.CryptographicException -> None
            | _ -> None
        match device with
        | Some id -> "device:" + id
        | None -> "account:" + name

    let rememberDevice (ctx: HttpContext) (username: string) =
        let value = (deviceProtector ctx).Protect(username.ToLowerInvariant() + "|" + Guid.NewGuid().ToString("N"))
        ctx.Response.Cookies.Append(DeviceCookie, value,
            CookieOptions(HttpOnly=true, Secure=true, SameSite=SameSiteMode.Strict, Path="/", MaxAge=Nullable(TimeSpan.FromDays 180.0)))

    // ---- second step ----

    let private codeAttempts = Security.AttemptLimiter(5, TimeSpan.FromMinutes 15.0)
    let private totpProtector ctx (userId: int) = (provider ctx).CreateProtector("Finance.Totp.v1", string userId)

    let private usesSecondStep (user: User) = not (String.IsNullOrEmpty user.TotpSecret)

    let private reveal ctx userId (encrypted: string) =
        if String.IsNullOrEmpty encrypted then None
        else
            try Some ((totpProtector ctx userId).Unprotect encrypted)
            with :? System.Security.Cryptography.CryptographicException -> None

    let private digits (code: string) = String.filter Char.IsAsciiDigit code

    /// Checks an authenticator code and uses it up.
    let private authenticatorCodeIsValid ctx (user: User) (code: string) =
        match reveal ctx user.Id user.TotpSecret with
        | Some secret ->
            match Totp.matchingStep secret DateTime.UtcNow (digits code) with
            | Some step -> Accounts.useTotpStep user.Id step
            | None -> false
        | None -> false

    let private codeProblem code message : HttpHandler = setStatusCode 401 >=> json {| error = message; code = code |}

    let private tooManyAttempts (wait: TimeSpan) : HttpHandler =
        setHttpHeader "Retry-After" (string (int (ceil wait.TotalSeconds)))
        >=> failWith 429 (sprintf "Too many attempts for this account. Try again in %d minutes." (max 1 (int (ceil wait.TotalMinutes))))

    /// None when the account has no second step or the code is right. A
    /// recovery code can stand in for a lost phone, but not for the password.
    let private checkSecondStep ctx key (user: User) (code: string) recoveryAllowed =
        if not (usesSecondStep user) then None
        elif String.IsNullOrWhiteSpace code then
            Some (codeProblem "second-factor-required" "Enter the code from your authenticator app.")
        else
            match codeAttempts.TryTake(key, DateTime.UtcNow) with
            | Some wait -> Some (tooManyAttempts wait)
            | None ->
                let valid =
                    code.Length <= 64
                    && (authenticatorCodeIsValid ctx user code
                        || (recoveryAllowed && Accounts.useRecoveryCode user.Id code))
                if valid then codeAttempts.Clear key; None
                else Some (codeProblem "second-factor-invalid" "That code is not valid. Codes change every 30 seconds and work once.")

    // ---- sessions ----

    let signIn (ctx: HttpContext) (user: User) remember = task {
        let now = DateTime.UtcNow
        let secret =
            Accounts.startSession user.Id remember (Security.describeClient (ctx.Request.Headers.UserAgent.ToString()))
                (Security.describeNetwork ctx.Connection.RemoteIpAddress) now
        let identity =
            ClaimsIdentity([| Claim(ClaimTypes.Name, user.Username)
                              Claim(ClaimTypes.NameIdentifier, user.Id.ToString())
                              Claim("session_version", user.SessionVersion)
                              Claim("sid", secret) |], CookieAuthenticationDefaults.AuthenticationScheme)
        let properties = AuthenticationProperties(IsPersistent = remember)
        if remember then properties.ExpiresUtc <- Nullable(DateTimeOffset(now, TimeSpan.Zero).AddDays 30.0)
        do! ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, ClaimsPrincipal(identity), properties)
    }

    let private sessionSecret (principal: ClaimsPrincipal) =
        match principal.FindFirst "sid" with
        | null -> None
        | claim -> Some claim.Value

    /// A cookie counts only while the server still knows its session.
    let principalIsValid (principal: ClaimsPrincipal) =
        match principal.FindFirst ClaimTypes.NameIdentifier, principal.FindFirst "session_version", sessionSecret principal with
        | null, _, _ | _, null, _ | _, _, None -> false
        | id, stamp, Some secret ->
            match Int32.TryParse id.Value with
            | true, userId ->
                match Storage.getUserById userId with
                | Some user ->
                    user.SessionVersion = stamp.Value
                    && not (user.ExpiresAt.HasValue && user.ExpiresAt.Value <= DateTime.UtcNow)
                    && Accounts.sessionIsValid userId secret DateTime.UtcNow
                | None -> false
            | _ -> false

    let private signOut (ctx: HttpContext) = ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)

    let loginHandler : HttpHandler = withBody<SignInRequest> (fun dto next ctx -> task {
        if not (Validation.validLogin { Username=dto.Username; Password=dto.Password }) then
            return! badRequest "Username and password are required and must be within length limits" next ctx
        else
            let key = attemptKey ctx dto.Username
            match attempts.TryTake(key, DateTime.UtcNow) with
            | Some wait -> return! tooManyAttempts wait next ctx
            | None ->
                let user = Storage.findForSignIn dto.Username
                let! verified = verifyPassword user dto.Password
                match user with
                | Some user when verified ->
                    match checkSecondStep ctx key user dto.Code true with
                    | Some problem -> return! problem next ctx
                    | None ->
                        attempts.Clear key
                        do! signIn ctx user dto.Remember
                        rememberDevice ctx user.Username
                        record ctx user.Id "signed-in"
                        return! success next ctx
                | _ ->
                    user |> Option.iter (fun u -> record ctx u.Id "sign-in-failed")
                    return! failWith 401 "Invalid credentials" next ctx
    })

    let registerHandler : HttpHandler = withBody<SignInRequest> (fun dto next ctx -> task {
        match Validation.validateRegistration dto.Username dto.Password with
        | Error errors -> return! validationErrors errors next ctx
        | Ok () ->
            let! hash = hashPassword dto.Password
            match Storage.tryCreateUser dto.Username hash with
            | None -> return! badRequest "Username already exists" next ctx
            | Some user ->
                do! signIn ctx user dto.Remember
                rememberDevice ctx user.Username
                record ctx user.Id "account-created"
                return! json {| status = "success"; recoveryCodes = Accounts.newRecoveryCodes user.Id |} next ctx
    })

    let logoutHandler : HttpHandler = fun next ctx -> task {
        match sessionSecret ctx.User with
        | Some secret -> Accounts.endSession (getUserId ctx) (Accounts.digest secret) |> ignore
        | None -> ()
        do! signOut ctx
        return! success next ctx
    }

    let sessionsHandler : HttpHandler = fun next ctx ->
        let current = sessionSecret ctx.User |> Option.map Accounts.digest
        let utc (d: DateTime) = DateTime.SpecifyKind(d, DateTimeKind.Utc)
        json {| sessions =
                  Accounts.sessions (getUserId ctx) DateTime.UtcNow
                  |> List.map (fun s -> {| id=s.Id; client=s.Client; network=s.Network; createdAt=utc s.CreatedAt; lastSeenAt=utc s.LastSeenAt; current=(Some s.Id = current) |})
                events =
                  Accounts.events (getUserId ctx)
                  |> List.map (fun e -> {| kind=e.Kind; at=utc e.At; times=e.Times; client=e.Client; network=e.Network |}) |} next ctx

    let endSessionHandler (id: string) : HttpHandler = fun next ctx ->
        if Accounts.endSession (getUserId ctx) id then success next ctx else notFound "Session" next ctx

    let revokeSessionsHandler : HttpHandler = fun next ctx -> task {
        let userId = getUserId ctx
        Accounts.endAllSessions userId
        record ctx userId "sessions-revoked"
        do! signOut ctx
        return! success next ctx
    }

    // ---- confirmed actions ----

    let private verifyBounded user (password: string) = task {
        if String.IsNullOrEmpty password || password.Length > 128 then return false
        else return! verifyPassword user password }

    /// A borrowed session must not be a way to try out passwords either.
    let private confirmKey (userId: int) = "confirm:" + string userId

    let private confirmedByPasskey ctx (user: User) (credential: string) = task {
        match! Passkeys.finishUsing ctx (Passkeys.confirming user.Id) credential with
        | Some owner -> return owner.Id = user.Id
        | None -> return false
    }

    /// Runs the action only after the password, and the code when the second
    /// step is on, were entered again, or a passkey was used. Guests have none.
    let confirmed guestAllowed (dto: ConfirmRequest) (action: User -> HttpHandler) : HttpHandler = fun next ctx -> task {
        match Storage.getUserById (getUserId ctx) with
        | None -> return! failWith 401 "Unauthorized" next ctx
        | Some user when user.IsGuest ->
            if guestAllowed then return! action user next ctx
            else return! conflict "Create an account first; guest access has no password." next ctx
        | Some user when not (String.IsNullOrEmpty dto.Passkey) ->
            let! verified = confirmedByPasskey ctx user dto.Passkey
            if verified then return! action user next ctx
            else return! badRequest "That passkey was not accepted. Try again." next ctx
        | Some user ->
            let key = confirmKey user.Id
            match attempts.TryTake(key, DateTime.UtcNow) with
            | Some wait -> return! tooManyAttempts wait next ctx
            | None ->
                let! verified = verifyBounded (Some user) dto.Password
                if not verified then return! badRequest "Current password is incorrect" next ctx
                else
                    match checkSecondStep ctx key user dto.Code true with
                    | Some problem -> return! problem next ctx
                    | None ->
                        attempts.Clear key
                        return! action user next ctx
    }

    let changePasswordHandler : HttpHandler = withBody<ChangePasswordRequest> (fun dto next ctx -> task {
        let user = Storage.getUserById (getUserId ctx)
        let key = confirmKey (getUserId ctx)
        match attempts.TryTake(key, DateTime.UtcNow) with
        | Some wait -> return! tooManyAttempts wait next ctx
        | None ->
        let! verified =
            match user with
            | Some user when not (String.IsNullOrEmpty dto.Passkey) -> confirmedByPasskey ctx user dto.Passkey
            | _ -> verifyBounded user dto.OldPassword
        match user with
        | Some user when verified ->
            attempts.Clear key
            match Validation.validateNewPassword user.Username dto.NewPassword with
            | Error errors -> return! validationErrors errors next ctx
            | Ok () ->
                let! current = ctx.AuthenticateAsync()
                let remember = not (isNull current.Properties) && current.Properties.IsPersistent
                let! hash = hashPassword dto.NewPassword
                Storage.updatePassword user.Id hash |> ignore
                Accounts.endAllSessions user.Id
                record ctx user.Id "password-changed"
                do! signIn ctx (Storage.getUserById user.Id).Value remember
                return! success next ctx
        | _ -> return! badRequest (if String.IsNullOrEmpty dto.Passkey then "Current password is incorrect" else "That passkey was not accepted. Try again.") next ctx
    })

    // ---- who is signed in ----

    let meHandler : HttpHandler = fun next ctx ->
        match Storage.getUserById (getUserId ctx) with
        | None -> failWith 401 "Unauthorized" next ctx
        | Some user ->
            let preferences = Storage.getPreferences user.Id
            json {| username=user.Username; guest=user.IsGuest
                    expiresAt=(user.ExpiresAt |> Option.ofNullable |> Option.map (fun d -> DateTime.SpecifyKind(d, DateTimeKind.Utc)))
                    secondStep=usesSecondStep user; passkeys=Passkeys.count user.Id; recoveryCodesLeft=Accounts.recoveryCodesLeft user.Id
                    timeZone=preferences.TimeZone; currency=preferences.Currency |} next ctx

    // ---- second step setup ----

    let startTotpHandler : HttpHandler = withBody<ConfirmRequest> (fun dto ->
        confirmed false dto (fun user next ctx ->
            let secret = Totp.newSecret ()
            Accounts.savePendingTotp user.Id ((totpProtector ctx user.Id).Protect secret)
            let size, path = Totp.setupUri ctx.Request.Host.Host user.Username secret |> Totp.qrPath
            json {| secret=secret; qrSize=size; qrPath=path |} next ctx))

    let enableTotpHandler : HttpHandler = withBody<TotpEnableRequest> (fun dto next ctx -> task {
        let user = Storage.getUserById (getUserId ctx)
        match user, user |> Option.bind (fun u -> reveal ctx u.Id u.TotpPending) with
        | Some user, Some secret ->
            match codeAttempts.TryTake(confirmKey user.Id, DateTime.UtcNow) with
            | Some wait -> return! tooManyAttempts wait next ctx
            | None ->
                let code = if isNull dto.Code || dto.Code.Length > 64 then "" else digits dto.Code
                match Totp.matchingStep secret DateTime.UtcNow code with
                | Some step when Accounts.enableTotp user.Id user.TotpPending step ->
                    codeAttempts.Clear(confirmKey user.Id)
                    record ctx user.Id "second-step-on"
                    return! json {| recoveryCodes=Accounts.newRecoveryCodes user.Id |} next ctx
                | _ -> return! badRequest "That code does not match. Check the clock of your phone and try the next code." next ctx
        | _ -> return! conflict "Start the setup again." next ctx
    })

    let disableTotpHandler : HttpHandler = withBody<ConfirmRequest> (fun dto ->
        confirmed false dto (fun user next ctx ->
            Accounts.disableTotp user.Id
            record ctx user.Id "second-step-off"
            success next ctx))

    let recoveryCodesHandler : HttpHandler = withBody<ConfirmRequest> (fun dto ->
        confirmed false dto (fun user next ctx ->
            record ctx user.Id "recovery-codes-renewed"
            json {| recoveryCodes=Accounts.newRecoveryCodes user.Id |} next ctx))

    /// A recovery code replaces a forgotten password. With the second step on,
    /// the authenticator is still needed, so a found sheet of codes is not enough.
    let recoverHandler : HttpHandler = withBody<RecoverRequest> (fun dto next ctx -> task {
        if String.IsNullOrEmpty dto.Username || dto.Username.Length > 50 || String.IsNullOrEmpty dto.RecoveryCode || dto.RecoveryCode.Length > 64 then
            return! badRequest "Enter your username and one recovery code." next ctx
        else
            match Validation.validateNewPassword dto.Username dto.NewPassword with
            | Error errors -> return! validationErrors errors next ctx
            | Ok () ->
                let key = attemptKey ctx dto.Username
                match attempts.TryTake(key, DateTime.UtcNow) with
                | Some wait -> return! tooManyAttempts wait next ctx
                | None ->
                    // Hashed first, so the answer takes equally long either way.
                    let! hash = hashPassword dto.NewPassword
                    match Storage.findForSignIn dto.Username with
                    | Some user when Accounts.hasRecoveryCode user.Id dto.RecoveryCode ->
                        match checkSecondStep ctx key user dto.Code false with
                        | Some problem -> return! problem next ctx
                        | None when not (Accounts.useRecoveryCode user.Id dto.RecoveryCode) ->
                            return! failWith 401 "That username and recovery code do not match." next ctx
                        | None ->
                            attempts.Clear key
                            Storage.updatePassword user.Id hash |> ignore
                            Accounts.endAllSessions user.Id
                            record ctx user.Id "password-recovered"
                            do! signIn ctx (Storage.getUserById user.Id).Value false
                            rememberDevice ctx user.Username
                            return! json {| status="success"; recoveryCodesLeft=Accounts.recoveryCodesLeft user.Id |} next ctx
                    | _ -> return! failWith 401 "That username and recovery code do not match." next ctx
    })

    // ---- guests ----

    let guestHandler : HttpHandler = withBody<GuestRequest> (fun dto next ctx -> task {
        if ctx.User.Identity.IsAuthenticated then return! conflict "You are already signed in." next ctx
        else
            match Accounts.createGuest DateTime.UtcNow with
            | None -> return! failWith 503 "All demo places are taken right now. Please try again later." next ctx
            | Some user ->
                if (Clock.tryZone dto.TimeZone).IsSome then
                    Storage.savePreferences user.Id { Storage.getPreferences user.Id with TimeZone = dto.TimeZone }
                DemoData.loadIn (prefersRomanian ctx) user.Id |> ignore
                let! _ = AnomalyEngine.tryRunAll analyticsWait ctx.RequestAborted user.Id
                do! signIn ctx user false
                return! success next ctx
    })

    let claimHandler : HttpHandler = withBody<ClaimRequest> (fun dto next ctx -> task {
        let userId = getUserId ctx
        match Storage.getUserById userId with
        | Some user when user.IsGuest ->
            match Validation.validateRegistration dto.Username dto.Password with
            | Error errors -> return! validationErrors errors next ctx
            | Ok () ->
                let! hash = hashPassword dto.Password
                if not (Accounts.claimGuest userId dto.Username hash) then return! badRequest "Username already exists" next ctx
                else
                    if not dto.KeepData then Storage.clearRecords userId
                    Accounts.endAllSessions userId
                    do! signIn ctx (Storage.getUserById userId).Value false
                    rememberDevice ctx dto.Username
                    record ctx userId "account-created"
                    return! json {| status="success"; recoveryCodes=Accounts.newRecoveryCodes userId |} next ctx
        | _ -> return! conflict "This is already a regular account." next ctx
    })

    // ---- the account's data ----

    let exportHandler : HttpHandler = fun next ctx -> task {
        ctx.SetContentType "application/json; charset=utf-8"
        ctx.SetHttpHeader("Content-Disposition", "attachment; filename=\"finance-export.json\"")
        do! Accounts.export (getUserId ctx) ctx.Response.Body
        return Some ctx
    }

    let clearRecordsHandler : HttpHandler = withBody<ConfirmRequest> (fun dto ->
        confirmed true dto (fun user next ctx ->
            Storage.clearRecords user.Id
            record ctx user.Id "records-erased"
            success next ctx))

    let deleteAccountHandler : HttpHandler = withBody<ConfirmRequest> (fun dto ->
        confirmed true dto (fun user next ctx -> task {
            Storage.deleteAccount user.Id
            do! signOut ctx
            return! success next ctx
        }))
