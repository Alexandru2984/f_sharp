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
