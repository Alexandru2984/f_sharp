namespace FinanceAnomalyDetector

open System
open Giraffe

/// Signing in with a passkey, and the passkeys of an account.
module PasskeyApi =
    open Http

    let private options (text: string) : HttpHandler = setContentType "application/json; charset=utf-8" >=> setBodyFromString text

    // ---- signing in ----

    let startSignIn : HttpHandler = fun next ctx -> task {
        let! text = Passkeys.startUsing ctx Passkeys.SignIn None
        return! options text next ctx
    }

    /// The device has checked a fingerprint, face or PIN, so no code is asked for.
    let signIn : HttpHandler = withBody<PasskeySignInRequest> (fun dto next ctx -> task {
        match! Passkeys.finishUsing ctx Passkeys.SignIn dto.Passkey with
        | None -> return! failWith 401 "That passkey was not accepted. It may have been removed from the account." next ctx
        | Some user ->
            do! AccountApi.signIn ctx user dto.Remember
            AccountApi.rememberDevice ctx user.Username
            AccountApi.record ctx user.Id "signed-in-passkey"
            return! success next ctx
    })

    /// Confirms a sensitive action in place of the password.
    let startConfirming : HttpHandler = fun next ctx -> task {
        match Storage.getUserById (getUserId ctx) with
        | Some user when Passkeys.count user.Id > 0 ->
            let! text = Passkeys.startUsing ctx (Passkeys.confirming user.Id) (Some user)
            return! options text next ctx
        | _ -> return! conflict "This account has no passkeys." next ctx
    }

    // ---- the account's passkeys ----

    let private full = sprintf "An account can hold at most %d passkeys." Passkeys.MaxPerUser

    let passkeys : HttpHandler = fun next ctx ->
        let utc (d: DateTime) = DateTime.SpecifyKind(d, DateTimeKind.Utc)
        json (Passkeys.list (getUserId ctx)
              |> List.map (fun k -> {| id=k.Id; name=k.Name; createdAt=utc k.CreatedAt; lastUsedAt=(k.LastUsedAt |> Option.ofNullable |> Option.map utc) |})) next ctx

    let startAdding : HttpHandler = withBody<ConfirmRequest> (fun dto ->
        AccountApi.confirmed false dto (fun user next ctx -> task {
            if Passkeys.count user.Id >= Passkeys.MaxPerUser then return! conflict full next ctx
            else
                let! text = Passkeys.startAdding ctx user
                return! options text next ctx
        }))

    let add : HttpHandler = withBody<PasskeyRequest> (fun dto next ctx -> task {
        let name =
            if String.IsNullOrWhiteSpace dto.Name then Security.describeClient (ctx.Request.Headers.UserAgent.ToString()) else dto.Name.Trim()
        match Storage.getUserById (getUserId ctx) with
        | Some _ when not (Validation.isValidString 60 name && Validation.isSingleLine name) -> return! badRequest "Use a name of at most 60 characters." next ctx
        | Some user when not user.IsGuest ->
            match! Passkeys.finishAdding ctx user dto.Passkey with
            | None -> return! badRequest "The passkey could not be added. Try again." next ctx
            | Some key when Passkeys.add user.Id name key DateTime.UtcNow ->
                AccountApi.record ctx user.Id "passkey-added"
                return! success next ctx
            | Some _ -> return! conflict full next ctx
        | _ -> return! failWith 401 "Unauthorized" next ctx
    })

    let remove (id: int) : HttpHandler = fun next ctx ->
        match Passkeys.remove (getUserId ctx) id with
        | None -> notFound "Passkey" next ctx
        | Some credentialId ->
            AccountApi.record ctx (getUserId ctx) "passkey-removed"
            json {| credentialId = Buffers.Text.Base64Url.EncodeToString credentialId |} next ctx
