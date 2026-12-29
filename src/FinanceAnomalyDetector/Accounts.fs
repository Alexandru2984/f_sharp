namespace FinanceAnomalyDetector

open System
open System.Security.Cryptography
open System.Text
open Dapper
open Microsoft.Data.Sqlite

/// Sessions and the account's security history.
module Accounts =
    [<CLIMutable>]
    type Session = {
        Id : string
        UserId : int
        CreatedAt : DateTime
        LastSeenAt : DateTime
        ExpiresAt : DateTime
        IdleMinutes : int
        Client : string
        Network : string
    }

    [<CLIMutable>]
    type SecurityEvent = { Kind : string; At : DateTime; Times : int; Client : string; Network : string }

    [<Literal>]
    let MaxSessions = 20
    [<Literal>]
    let MaxEvents = 50

    let private connect () =
        let conn = new SqliteConnection(Storage.connectionString)
        conn.Open()
        conn

    /// Secrets are random and long, so a plain digest is enough to keep the
    /// database from containing anything that can be replayed.
    let digest (secret: string) = secret |> Encoding.UTF8.GetBytes |> SHA256.HashData |> Convert.ToHexString

    // ---- sessions ----

    /// Creates a session and returns the secret that goes into the cookie.
    let startSession userId remember (client: string) (network: string) (now: DateTime) =
        let secret = RandomNumberGenerator.GetHexString 64
        use conn = connect ()
        use tx = conn.BeginTransaction()
        conn.Execute("""INSERT INTO Sessions(Id,UserId,CreatedAt,LastSeenAt,ExpiresAt,IdleMinutes,Client,Network)
            VALUES(@Id,@UserId,@Now,@Now,@ExpiresAt,@IdleMinutes,@Client,@Network)""",
            {| Id=digest secret; UserId=userId; Now=now; Client=client; Network=network
               ExpiresAt=now.AddDays(if remember then 90.0 else 30.0); IdleMinutes=(if remember then 30*24*60 else 8*60) |}, tx) |> ignore
        conn.Execute("""DELETE FROM Sessions WHERE UserId=@UserId AND Id NOT IN
            (SELECT Id FROM Sessions WHERE UserId=@UserId ORDER BY LastSeenAt DESC, CreatedAt DESC LIMIT @Max)""", {| UserId=userId; Max=MaxSessions |}, tx) |> ignore
        tx.Commit()
        secret

    let private alive (now: DateTime) session =
        session.ExpiresAt > now && session.LastSeenAt.AddMinutes(float session.IdleMinutes) > now

    let sessionIsValid userId secret (now: DateTime) =
        use conn = connect ()
        let id = digest secret
        match conn.Query<Session>("SELECT * FROM Sessions WHERE Id=@Id AND UserId=@UserId", {| Id=id; UserId=userId |}) |> Seq.tryHead with
        | Some session when alive now session ->
            if now - session.LastSeenAt > TimeSpan.FromMinutes 5.0 then
                // Best effort: a busy database must not sign anybody out.
                try conn.Execute("UPDATE Sessions SET LastSeenAt=@Now WHERE Id=@Id", {| Now=now; Id=id |}, commandTimeout=1) |> ignore
                with :? SqliteException -> ()
            true
        | _ -> false

    let sessions userId (now: DateTime) =
        use conn = connect ()
        conn.Query<Session>("SELECT * FROM Sessions WHERE UserId=@UserId ORDER BY LastSeenAt DESC", {| UserId=userId |})
        |> Seq.filter (alive now) |> List.ofSeq

    let endSession userId (id: string) =
        use conn = connect ()
        conn.Execute("DELETE FROM Sessions WHERE Id=@Id AND UserId=@UserId", {| Id=id; UserId=userId |}) > 0

    /// Rotates the stamp in every cookie and forgets the sessions behind them.
    let endAllSessions userId =
        use conn = connect ()
        use tx = conn.BeginTransaction()
        conn.Execute("UPDATE Users SET SessionVersion=lower(hex(randomblob(32))) WHERE Id=@Id", {| Id=userId |}, tx) |> ignore
        conn.Execute("DELETE FROM Sessions WHERE UserId=@Id", {| Id=userId |}, tx) |> ignore
        tx.Commit()

    // ---- security history ----

    /// Repeats of the same kind within an hour are counted on one line, so a
    /// flood of failed attempts cannot push older entries out.
    let record userId (kind: string) (client: string) (network: string) (now: DateTime) =
        use conn = connect ()
        use tx = conn.BeginTransaction()
        let p = {| UserId=userId; Kind=kind; Client=client; Network=network; Now=now; Since=now.AddHours(-1.0); Max=MaxEvents |}
        let merged =
            kind = "sign-in-failed"
            && conn.Execute("""UPDATE SecurityEvents SET Times=Times+1,At=@Now,Client=@Client,Network=@Network
                WHERE Id=(SELECT Id FROM SecurityEvents WHERE UserId=@UserId AND Kind=@Kind AND At>@Since ORDER BY Id DESC LIMIT 1)""", p, tx) > 0
        if not merged then
            conn.Execute("INSERT INTO SecurityEvents(UserId,Kind,At,Times,Client,Network) VALUES(@UserId,@Kind,@Now,1,@Client,@Network)", p, tx) |> ignore
            conn.Execute("""DELETE FROM SecurityEvents WHERE UserId=@UserId AND Id NOT IN
                (SELECT Id FROM SecurityEvents WHERE UserId=@UserId ORDER BY Id DESC LIMIT @Max)""", p, tx) |> ignore
        tx.Commit()

    let events userId =
        use conn = connect ()
        conn.Query<SecurityEvent>("SELECT Kind,At,Times,Client,Network FROM SecurityEvents WHERE UserId=@UserId ORDER BY At DESC, Id DESC", {| UserId=userId |}) |> List.ofSeq

    let pruneSessions (now: DateTime) =
        use conn = connect ()
        conn.Execute("DELETE FROM Sessions WHERE ExpiresAt<=@Now OR LastSeenAt<@Idle", {| Now=now; Idle=now.AddDays(-30.0) |}) |> ignore

    // ---- second step ----

    let savePendingTotp userId (encrypted: string) =
        use conn = connect ()
        conn.Execute("UPDATE Users SET TotpPending=@Secret WHERE Id=@Id", {| Id=userId; Secret=encrypted |}) |> ignore

    /// The pending secret becomes active only if it is still the one confirmed.
    let enableTotp userId (encrypted: string) (step: int64) =
        use conn = connect ()
        conn.Execute("UPDATE Users SET TotpSecret=TotpPending,TotpPending=NULL,TotpLastStep=@Step WHERE Id=@Id AND TotpPending=@Secret",
            {| Id=userId; Secret=encrypted; Step=step |}) > 0

    let disableTotp userId =
        use conn = connect ()
        conn.Execute("UPDATE Users SET TotpSecret=NULL,TotpPending=NULL,TotpLastStep=0 WHERE Id=@Id", {| Id=userId |}) |> ignore

    /// Each code works once: a step can only move forward.
    let useTotpStep userId (step: int64) =
        use conn = connect ()
        conn.Execute("UPDATE Users SET TotpLastStep=@Step WHERE Id=@Id AND TotpLastStep<@Step", {| Id=userId; Step=step |}) > 0

    // ---- recovery codes ----

    [<Literal>]
    let RecoveryCodeCount = 8

    /// Codes are written by hand, so separators and letter case do not matter.
    let normalizeCode (code: string) =
        if isNull code then "" else code.ToUpperInvariant() |> String.filter Char.IsAsciiLetterOrDigit

    let newRecoveryCodes userId =
        let codes = [ for _ in 1 .. RecoveryCodeCount -> Totp.toBase32 (RandomNumberGenerator.GetBytes 10) ]
        use conn = connect ()
        use tx = conn.BeginTransaction()
        conn.Execute("DELETE FROM RecoveryCodes WHERE UserId=@UserId", {| UserId=userId |}, tx) |> ignore
        for code in codes do
            conn.Execute("INSERT INTO RecoveryCodes(UserId,CodeHash) VALUES(@UserId,@Hash)", {| UserId=userId; Hash=digest code |}, tx) |> ignore
        tx.Commit()
        codes |> List.map (fun code -> String.Join("-", code |> Seq.chunkBySize 4 |> Seq.map String))

    let recoveryCodesLeft userId =
        use conn = connect ()
        conn.QuerySingle<int>("SELECT COUNT(*) FROM RecoveryCodes WHERE UserId=@UserId", {| UserId=userId |})

    let hasRecoveryCode userId code =
        use conn = connect ()
        conn.QuerySingle<int>("SELECT COUNT(*) FROM RecoveryCodes WHERE UserId=@UserId AND CodeHash=@Hash", {| UserId=userId; Hash=digest (normalizeCode code) |}) > 0

    let useRecoveryCode userId code =
        use conn = connect ()
        conn.Execute("DELETE FROM RecoveryCodes WHERE UserId=@UserId AND CodeHash=@Hash", {| UserId=userId; Hash=digest (normalizeCode code) |}) > 0

    // ---- guests ----

    [<Literal>]
    let MaxGuests = 300
    let guestLifetime = TimeSpan.FromHours 24.0

    /// None while the maximum number of guests is active.
    let createGuest (now: DateTime) =
        use conn = connect ()
        conn.Query<User>("""INSERT INTO Users(Username,PasswordHash,SessionVersion,CreatedAt,IsGuest,ExpiresAt)
            SELECT @Name,'!',lower(hex(randomblob(32))),@Now,1,@ExpiresAt WHERE (SELECT COUNT(*) FROM Users WHERE IsGuest=1)<@Max RETURNING *""",
            {| Name="guest-" + RandomNumberGenerator.GetHexString(12, true); Now=now; ExpiresAt=now+guestLifetime; Max=MaxGuests |}) |> Seq.tryHead

    /// Turns a guest into a regular account; false when the name is taken.
    let claimGuest userId (username: string) (passwordHash: string) =
        use conn = connect ()
        conn.Execute("""UPDATE Users SET Username=@Name,PasswordHash=@Hash,IsGuest=0,ExpiresAt=NULL WHERE Id=@Id AND IsGuest=1
            AND NOT EXISTS(SELECT 1 FROM Users WHERE Username=@Name COLLATE NOCASE AND Id<>@Id)""", {| Id=userId; Name=username; Hash=passwordHash |}) > 0

    let removeExpiredGuests (now: DateTime) =
        let expired =
            use conn = connect ()
            conn.Query<int>("SELECT Id FROM Users WHERE IsGuest=1 AND ExpiresAt<=@Now LIMIT 50", {| Now=now |}) |> List.ofSeq
        expired |> List.iter Storage.deleteAccount

    // ---- export ----

    /// Secrets and digests are useless to the owner and stay out of the export.
    let private hiddenColumns = set [ "Sessions.Id"; "Passkeys.CredentialId"; "Passkeys.PublicKey"; "CSharpConnections.TokenCiphertext"; "ImportProfiles.Signature" ]

    /// Writes everything the account holds, row by row.
    let export userId (output: IO.Stream) = task {
        use writer = new Json.Utf8JsonWriter(output)
        use conn = connect ()
        writer.WriteStartObject()
        writer.WriteString("exportedAt", DateTime.UtcNow)
        writer.WriteString("username", (Storage.getUserById userId).Value.Username)
        for table in Storage.accountTables |> List.filter ((<>) "RecoveryCodes") do
            writer.WriteStartArray(Json.JsonNamingPolicy.CamelCase.ConvertName table)
            use command = conn.CreateCommand(CommandText = sprintf "SELECT * FROM %s WHERE UserId=$id" table)
            command.Parameters.AddWithValue("$id", userId) |> ignore
            use reader = command.ExecuteReader()
            while reader.Read() do
                writer.WriteStartObject()
                for i in 0 .. reader.FieldCount - 1 do
                    let column = reader.GetName i
                    if column <> "UserId" && not (hiddenColumns.Contains(table + "." + column)) then
                        let name = Json.JsonNamingPolicy.CamelCase.ConvertName column
                        match reader.GetValue i with
                        | :? int64 as n -> writer.WriteNumber(name, n)
                        | :? double as n -> writer.WriteNumber(name, decimal n)
                        | :? string as s -> writer.WriteString(name, s)
                        | _ -> writer.WriteNull name
                writer.WriteEndObject()
                if writer.BytesPending > 65536 then do! writer.FlushAsync()
            writer.WriteEndArray()
        writer.WriteEndObject()
        do! writer.FlushAsync()
    }
