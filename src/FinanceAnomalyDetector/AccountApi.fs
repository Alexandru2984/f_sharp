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
    let private record (ctx: HttpContext) userId kind =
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

    let private rememberDevice (ctx: HttpContext) (username: string) =
        let value = (deviceProtector ctx).Protect(username.ToLowerInvariant() + "|" + Guid.NewGuid().ToString("N"))
        ctx.Response.Cookies.Append(DeviceCookie, value,
            CookieOptions(HttpOnly=true, Secure=true, SameSite=SameSiteMode.Strict, Path="/", MaxAge=Nullable(TimeSpan.FromDays 180.0)))

    let private tooManyAttempts (wait: TimeSpan) : HttpHandler =
        setHttpHeader "Retry-After" (string (int (ceil wait.TotalSeconds)))
        >=> failWith 429 (sprintf "Too many attempts for this account. Try again in %d minutes." (max 1 (int (ceil wait.TotalMinutes))))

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
                return! success next ctx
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

    let changePasswordHandler : HttpHandler = withBody<ChangePasswordRequest> (fun dto next ctx -> task {
        let user = Storage.getUserById (getUserId ctx)
        let! verified = task {
            if String.IsNullOrEmpty dto.OldPassword || dto.OldPassword.Length > 128 then return false
            else return! verifyPassword user dto.OldPassword }
        match user with
        | Some user when verified ->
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
        | _ -> return! badRequest "Current password is incorrect" next ctx
    })
