[<Xunit.Collection("storage")>]
module PasskeyTests

open System
open System.Buffers.Text
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Xunit
open FinanceAnomalyDetector

let private origin = "https://finance.example"
let private keys = EphemeralDataProtectionProvider()
let private services = ServiceCollection().AddSingleton<IDataProtectionProvider>(keys).BuildServiceProvider()

/// A request from a browser at `origin`, carrying the cookies of an earlier answer.
let private request (earlier: HttpContext option) : HttpContext =
    let ctx = DefaultHttpContext(RequestServices = services)
    ctx.Request.Scheme <- "https"
    ctx.Request.Host <- HostString "finance.example"
    ctx.Request.Headers.Origin <- origin
    earlier |> Option.iter (fun previous ->
        // Like in a browser, the last value of a cookie counts.
        ctx.Request.Headers.Cookie <- Microsoft.Extensions.Primitives.StringValues((Seq.last previous.Response.Headers.SetCookie).Split(';')[0]))
    ctx

type private Answer = { Origin : string; Site : string; Flags : byte; Count : int; Challenge : string option; Handle : string option }
let private honest = { Origin=origin; Site="finance.example"; Flags=0x05uy; Count=0; Challenge=None; Handle=None }

/// What a phone or a security key does, with one key pair.
type private Authenticator() =
    let key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
    let id = RandomNumberGenerator.GetBytes 32
    let encode (bytes: byte[]) = Base64Url.EncodeToString bytes
    let data (answer: Answer) =
        let count = BitConverter.GetBytes answer.Count
        Array.concat [ SHA256.HashData(Encoding.UTF8.GetBytes answer.Site); [| answer.Flags |]; (if BitConverter.IsLittleEndian then Array.rev count else count) ]
    let client kind (options: string) (answer: Answer) =
        let asked = JsonDocument.Parse(options).RootElement.GetProperty("challenge").GetString()
        JsonSerializer.SerializeToUtf8Bytes {| ``type``=kind; challenge=defaultArg answer.Challenge asked; origin=answer.Origin; crossOrigin=false |}
    let credential (response: obj) =
        JsonSerializer.Serialize {| id=encode id; rawId=encode id; ``type``="public-key"; clientExtensionResults=obj(); response=response |}
    member _.Id = id
    member _.Create(options: string, answer: Answer) =
        let point = key.ExportParameters(false).Q
        // {1: 2, 3: -7, -1: 1, -2: x, -3: y} and {"fmt": "none", "attStmt": {}, "authData": ...} in CBOR.
        let publicKey = Array.concat [ [| 0xA5uy; 1uy; 2uy; 3uy; 0x26uy; 0x20uy; 1uy; 0x21uy; 0x58uy; 32uy |]; point.X; [| 0x22uy; 0x58uy; 32uy |]; point.Y ]
        let authData = Array.concat [ data { answer with Flags = answer.Flags ||| 0x40uy }; Array.zeroCreate 16; [| 0uy; 32uy |]; id; publicKey ]
        let text (value: string) = Array.append [| 0x60uy + byte value.Length |] (Encoding.ASCII.GetBytes value)
        let attestation = Array.concat [ [| 0xA3uy |]; text "fmt"; text "none"; text "attStmt"; [| 0xA0uy |]; text "authData"; [| 0x58uy; byte authData.Length |]; authData ]
        credential {| clientDataJSON=encode (client "webauthn.create" options answer); attestationObject=encode attestation; transports=[| "internal" |] |}
    member _.Sign(options: string, userId: int, answer: Answer) =
        let authData, clientData = data answer, client "webauthn.get" options answer
        let signature = key.SignData(Array.append authData (SHA256.HashData clientData), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
        credential {| clientDataJSON=encode clientData; authenticatorData=encode authData; signature=encode signature
                      userHandle=encode (Encoding.UTF8.GetBytes(defaultArg answer.Handle (string userId))) |}

let private account () = (Storage.getUserById (StorageEngineTests.freshUser ())).Value

let private register (user: User) (device: Authenticator) answer =
    let asked = request None
    let options = (Passkeys.startAdding asked user).Result
    match (Passkeys.finishAdding (request (Some asked)) user (device.Create(options, answer))).Result with
    | Some key -> Passkeys.add user.Id "Phone" key DateTime.UtcNow
    | None -> false

let private signInAs (user: User) (device: Authenticator) answer =
    let asked = request None
    let options = (Passkeys.startUsing asked Passkeys.SignIn None).Result
    (Passkeys.finishUsing (request (Some asked)) Passkeys.SignIn (device.Sign(options, user.Id, answer))).Result |> Option.map _.Id

[<Fact>]
let ``a passkey signs in its own account and remembers its last use`` () =
    let user, device = account (), Authenticator()
    Assert.True(register user device honest)
    Assert.False((Passkeys.list user.Id).Head.LastUsedAt.HasValue)
    Assert.Equal(Some user.Id, signInAs user device honest)
    Assert.True((Passkeys.list user.Id).Head.LastUsedAt.HasValue)

[<Fact>]
let ``options ask for a verified person and name no account`` () =
    let options = JsonDocument.Parse((Passkeys.startUsing (request None) Passkeys.SignIn None).Result).RootElement
    Assert.Equal("required", options.GetProperty("userVerification").GetString())
    Assert.Equal("finance.example", options.GetProperty("rpId").GetString())
    Assert.Equal(0, options.GetProperty("allowCredentials").GetArrayLength())
    let creation = JsonDocument.Parse((Passkeys.startAdding (request None) (account ())).Result).RootElement
    Assert.Equal("required", creation.GetProperty("authenticatorSelection").GetProperty("userVerification").GetString())
    Assert.Equal("required", creation.GetProperty("authenticatorSelection").GetProperty("residentKey").GetString())

[<Fact>]
let ``answers for another site, challenge or account, or without a verified person, are refused`` () =
    let user, other, device = account (), account (), Authenticator()
    Assert.True(register user device honest)
    let refused =
        [ { honest with Origin="https://evil.example" }
          { honest with Site="evil.example" }
          { honest with Flags=0x01uy }
          { honest with Flags=0x04uy }
          { honest with Challenge=Some (Base64Url.EncodeToString(RandomNumberGenerator.GetBytes 32)) }
          { honest with Handle=Some (string other.Id) }
          { honest with Handle=Some "" } ]
    for answer in refused do Assert.Equal(None, signInAs user device answer)
    // A key nobody has registered, and one that was removed.
    Assert.Equal(None, signInAs user (Authenticator()) honest)
    Assert.Equal<byte[]>(device.Id, (Passkeys.remove user.Id (Passkeys.list user.Id).Head.Id).Value)
    Assert.Equal(None, signInAs user device honest)

[<Fact>]
let ``registration refuses other sites and people the device did not verify`` () =
    let user = account ()
    for answer in [ { honest with Origin="https://evil.example" }; { honest with Site="evil.example" }; { honest with Flags=0x01uy } ] do
        Assert.False(register user (Authenticator()) answer)
    Assert.Empty(Passkeys.list user.Id)

[<Fact>]
let ``an answer works once, only for its purpose and only with its cookie`` () =
    let user, other, device = account (), account (), Authenticator()
    Assert.True(register user device honest)
    let asked = request None
    let answer = device.Sign((Passkeys.startUsing asked Passkeys.SignIn None).Result, user.Id, honest)
    let using purpose ctx = (Passkeys.finishUsing ctx purpose answer).Result |> Option.isSome
    Assert.False(using Passkeys.SignIn (request None))
    Assert.False(using (Passkeys.confirming user.Id) (request (Some asked)))
    Assert.True(using Passkeys.SignIn (request (Some asked)))
    Assert.False(using Passkeys.SignIn (request (Some asked)))
    // Confirming for one account does not confirm for another.
    let mine = request None
    let confirmation = device.Sign((Passkeys.startUsing mine (Passkeys.confirming user.Id) (Some user)).Result, user.Id, honest)
    Assert.True((Passkeys.finishUsing (request (Some mine)) (Passkeys.confirming other.Id) confirmation).Result.IsNone)
    Assert.True((Passkeys.finishUsing (request (Some mine)) (Passkeys.confirming user.Id) confirmation).Result.IsSome)

[<Fact>]
let ``one passkey can confirm that another is added`` () =
    let user, device, second = account (), Authenticator(), Authenticator()
    Assert.True(register user device honest)
    let asked = request None
    let answer = device.Sign((Passkeys.startUsing asked (Passkeys.confirming user.Id) (Some user)).Result, user.Id, honest)
    // The same response ends the first challenge and starts the next.
    let confirming = request (Some asked)
    Assert.True((Passkeys.finishUsing confirming (Passkeys.confirming user.Id) answer).Result.IsSome)
    let options = (Passkeys.startAdding confirming user).Result
    Assert.Equal(1, JsonDocument.Parse(options).RootElement.GetProperty("excludeCredentials").GetArrayLength())
    Assert.True((Passkeys.finishAdding (request (Some confirming)) user (second.Create(options, honest))).Result.IsSome)

[<Fact>]
let ``a copied key is noticed by its counter`` () =
    let user, device = account (), Authenticator()
    Assert.True(register user device { honest with Count=5 })
    Assert.Equal(Some user.Id, signInAs user device { honest with Count=6 })
    Assert.Equal(None, signInAs user device { honest with Count=6 })
    Assert.Equal(None, signInAs user device { honest with Count=2 })
    Assert.Equal(Some user.Id, signInAs user device { honest with Count=7 })

[<Theory>]
[<InlineData(null)>]
[<InlineData("")>]
[<InlineData("{}")>]
[<InlineData("not json")>]
[<InlineData("{\"id\":\"AA\",\"rawId\":\"AA\",\"type\":\"public-key\",\"response\":{}}")>]
let ``malformed answers are refused`` (credential: string) =
    let user = account ()
    let asked = request None
    (Passkeys.startUsing asked Passkeys.SignIn None).Result |> ignore
    Assert.True((Passkeys.finishUsing (request (Some asked)) Passkeys.SignIn credential).Result.IsNone)
    let creating = request None
    (Passkeys.startAdding creating user).Result |> ignore
    Assert.True((Passkeys.finishAdding (request (Some creating)) user credential).Result.IsNone)

[<Fact>]
let ``keys belong to one account, are limited, stay after emptying it and go with it`` () =
    let user, other, device = account (), account (), Authenticator()
    Assert.True(register user device honest)
    Assert.False(register other device honest)
    for _ in 2 .. Passkeys.MaxPerUser do Assert.True(register user (Authenticator()) honest)
    Assert.False(register user (Authenticator()) honest)
    Assert.True((Passkeys.remove other.Id (Passkeys.list user.Id).Head.Id).IsNone)
    Storage.clearRecords user.Id
    Assert.Equal(Passkeys.MaxPerUser, Passkeys.count user.Id)
    Storage.deleteAccount user.Id
    Assert.Equal(0, Passkeys.count user.Id)
    Assert.Equal(None, signInAs user device honest)
