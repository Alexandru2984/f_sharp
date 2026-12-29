namespace FinanceAnomalyDetector

open System
open System.Collections.Concurrent
open System.Threading.Tasks
open Dapper
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Identity
open Microsoft.Data.Sqlite
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open Microsoft.Extensions.Options

/// Passkeys: the stored public keys, and sign-in challenges checked by the
/// WebAuthn implementation of ASP.NET Core.
module Passkeys =
    [<CLIMutable>]
    type Passkey = {
        Id : int
        UserId : int
        CredentialId : byte[]
        PublicKey : byte[]
        Name : string
        SignCount : int64
        Transports : string
        BackupEligible : bool
        BackedUp : bool
        CreatedAt : DateTime
        LastUsedAt : Nullable<DateTime>
    }

    [<Literal>]
    let MaxPerUser = 10

    let private connect () =
        let conn = new SqliteConnection(Storage.connectionString)
        conn.Open()
        conn

    // ---- stored keys ----

    let list userId =
        use conn = connect ()
        conn.Query<Passkey>("SELECT * FROM Passkeys WHERE UserId=@UserId ORDER BY Id", {| UserId=userId |}) |> List.ofSeq

    let count userId =
        use conn = connect ()
        conn.QuerySingle<int>("SELECT COUNT(*) FROM Passkeys WHERE UserId=@UserId", {| UserId=userId |})

    let private find (credentialId: byte[]) =
        use conn = connect ()
        conn.Query<Passkey>("SELECT * FROM Passkeys WHERE CredentialId=@Id", {| Id=credentialId |}) |> Seq.tryHead

    /// False when the account is full or the key is already in use.
    let add userId (name: string) (key: UserPasskeyInfo) (now: DateTime) =
        use conn = connect ()
        conn.Execute("""INSERT OR IGNORE INTO Passkeys(UserId,CredentialId,PublicKey,Name,SignCount,Transports,BackupEligible,BackedUp,CreatedAt)
            SELECT @UserId,@CredentialId,@PublicKey,@Name,@SignCount,@Transports,@BackupEligible,@BackedUp,@Now
            WHERE (SELECT COUNT(*) FROM Passkeys WHERE UserId=@UserId)<@Max""",
            {| UserId=userId; CredentialId=key.CredentialId; PublicKey=key.PublicKey; Name=name; SignCount=int64 key.SignCount
               Transports=String.Join(',', key.Transports |> Option.ofObj |> Option.defaultValue [||]); BackupEligible=key.IsBackupEligible
               BackedUp=key.IsBackedUp; Now=now; Max=MaxPerUser |}) > 0

    let private recordUse (key: UserPasskeyInfo) (now: DateTime) =
        use conn = connect ()
        conn.Execute("UPDATE Passkeys SET SignCount=@SignCount,BackedUp=@BackedUp,LastUsedAt=@Now WHERE CredentialId=@Id",
            {| Id=key.CredentialId; SignCount=int64 key.SignCount; BackedUp=key.IsBackedUp; Now=now |}) |> ignore

    /// The removed key's identifier, so that the browser can forget it too.
    let remove userId (id: int) =
        use conn = connect ()
        conn.Query<byte[]>("DELETE FROM Passkeys WHERE Id=@Id AND UserId=@UserId RETURNING CredentialId", {| Id=id; UserId=userId |}) |> Seq.tryHead

    // ---- WebAuthn ----

    let private info (key: Passkey) =
        // Only keys used with a fingerprint, face or PIN are ever stored.
        UserPasskeyInfo(key.CredentialId, key.PublicKey, DateTimeOffset(DateTime.SpecifyKind(key.CreatedAt, DateTimeKind.Utc)), uint32 key.SignCount,
            key.Transports.Split(',', StringSplitOptions.RemoveEmptyEntries), true, key.BackupEligible, key.BackedUp, [||], [||], Name = key.Name)

    let private nobody = Unchecked.defaultof<User>
    let private unused<'T> () : 'T = raise (NotSupportedException())

    /// Only what the framework looks up; accounts are changed through Storage and Accounts.
    type private Store() =
        let account id = Storage.getUserById id |> Option.filter (fun user -> not user.IsGuest) |> Option.defaultValue nobody
        interface IUserPasskeyStore<User> with
            member _.Dispose() = ()
            member _.GetUserIdAsync(user, _) = Task.FromResult(string user.Id)
            member _.GetUserNameAsync(user, _) = Task.FromResult user.Username
            member _.FindByIdAsync(userId, _) =
                match Int32.TryParse userId with
                | true, id -> Task.FromResult(account id)
                | _ -> Task.FromResult nobody
            member _.FindByPasskeyIdAsync(credentialId, _) =
                Task.FromResult(find credentialId |> Option.map (fun key -> account key.UserId) |> Option.defaultValue nobody)
            member _.FindPasskeyAsync(user, credentialId, _) =
                Task.FromResult(find credentialId |> Option.filter (fun key -> key.UserId = user.Id) |> Option.map info |> Option.toObj)
            member _.GetPasskeysAsync(user, _) = Task.FromResult(list user.Id |> List.map info |> ResizeArray :> Collections.Generic.IList<_>)
            member _.AddOrUpdatePasskeyAsync(_, _, _) = unused ()
            member _.RemovePasskeyAsync(_, _, _) = unused ()
            member _.SetUserNameAsync(_, _, _) = unused ()
            member _.GetNormalizedUserNameAsync(_, _) = unused ()
            member _.SetNormalizedUserNameAsync(_, _, _) = unused ()
            member _.CreateAsync(_, _) = unused ()
            member _.UpdateAsync(_, _) = unused ()
            member _.DeleteAsync(_, _) = unused ()
            member _.FindByNameAsync(_, _) = unused ()

    /// A key replaces both the password and the code, so the device must check
    /// who is using it. Discoverable keys need no username.
    let private handler =
        lazy (
            let users = new UserManager<User>(new Store(), null, null, null, null, null, null, null, NullLogger<UserManager<User>>.Instance)
            PasskeyHandler<User>(users, Options.Create(IdentityPasskeyOptions(UserVerificationRequirement = "required", ResidentKeyRequirement = "required"))))

    // ---- challenges ----

    [<Literal>]
    let ChallengeCookie = "__Host-FinancePasskey"
    let private lifetime = TimeSpan.FromMinutes 5.0
    let private cookieOptions maxAge = CookieOptions(HttpOnly=true, Secure=true, SameSite=SameSiteMode.Strict, Path="/", MaxAge=Nullable maxAge)

    /// The browser carries the challenge, encrypted and bound to its purpose,
    /// so that strangers asking for challenges cost no memory.
    let private protector (ctx: HttpContext) (purpose: string) =
        ctx.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("Finance.Passkey.v1", purpose).ToTimeLimitedDataProtector()

    let private remember (ctx: HttpContext) purpose (state: string) =
        ctx.Response.Cookies.Append(ChallengeCookie, (protector ctx purpose).Protect(state, lifetime), cookieOptions lifetime)

    let private recall (ctx: HttpContext) purpose =
        match ctx.Request.Cookies.TryGetValue ChallengeCookie with
        | true, value when value.Length < 4096 ->
            ctx.Response.Cookies.Delete(ChallengeCookie, cookieOptions TimeSpan.Zero)
            try Some ((protector ctx purpose).Unprotect value)
            with :? Security.Cryptography.CryptographicException -> None
        | _ -> None

    let private answered = ConcurrentDictionary<string, DateTime>()

    /// True the first time only: an answer that was overheard cannot be repeated.
    let private firstAnswer (state: string) =
        let now = DateTime.UtcNow
        for old in answered do
            if old.Value <= now then answered.TryRemove old.Key |> ignore
        answered.TryAdd(Accounts.digest state, now + lifetime)

    [<Literal>]
    let SignIn = "sign-in"
    let confirming (userId: int) = "confirm:" + string userId
    let private adding (userId: int) = "add:" + string userId

    /// Options for the browser. Without a user, any key of this site may answer.
    let startUsing (ctx: HttpContext) purpose (user: User option) = task {
        let! options = handler.Value.MakeRequestOptionsAsync(Option.defaultValue nobody user, ctx)
        remember ctx purpose options.AssertionState
        return options.RequestOptionsJson
    }

    /// The account whose key signed the challenge.
    let finishUsing (ctx: HttpContext) purpose (credential: string) = task {
        match recall ctx purpose with
        | Some state when not (String.IsNullOrEmpty credential) ->
            let! result = handler.Value.PerformAssertionAsync(PasskeyAssertionContext(HttpContext=ctx, CredentialJson=credential, AssertionState=state))
            if result.Succeeded && firstAnswer state then
                recordUse result.Passkey DateTime.UtcNow
                return Some result.User
            else return None
        | _ -> return None
    }

    let startAdding (ctx: HttpContext) (user: User) = task {
        let! options = handler.Value.MakeCreationOptionsAsync(PasskeyUserEntity(Id=string user.Id, Name=user.Username, DisplayName=user.Username), ctx)
        remember ctx (adding user.Id) options.AttestationState
        return options.CreationOptionsJson
    }

    let finishAdding (ctx: HttpContext) (user: User) (credential: string) = task {
        match recall ctx (adding user.Id) with
        | Some state when not (String.IsNullOrEmpty credential) ->
            let! result = handler.Value.PerformAttestationAsync(PasskeyAttestationContext(HttpContext=ctx, CredentialJson=credential, AttestationState=state))
            return if result.Succeeded && firstAnswer state then Some result.Passkey else None
        | _ -> return None
    }
