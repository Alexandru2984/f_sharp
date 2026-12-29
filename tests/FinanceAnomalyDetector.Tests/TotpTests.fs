module TotpTests

open System
open System.Text
open Xunit
open FinanceAnomalyDetector

let private rfcSecret = Totp.toBase32 (Encoding.ASCII.GetBytes "12345678901234567890")

[<Theory>]
[<InlineData(59L, "287082")>]
[<InlineData(1111111109L, "081804")>]
[<InlineData(1111111111L, "050471")>]
[<InlineData(1234567890L, "005924")>]
[<InlineData(2000000000L, "279037")>]
[<InlineData(20000000000L, "353130")>]
let ``codes match the vectors of RFC 6238`` (seconds: int64) (expected: string) =
    Assert.Equal(expected, Totp.codeAt rfcSecret (seconds / 30L))

[<Fact>]
let ``base32 matches RFC 4648 and round-trips`` () =
    Assert.Equal("MZXW6YTBOI", Totp.toBase32 (Encoding.ASCII.GetBytes "foobar"))
    for length in 1 .. 40 do
        let bytes = Security.Cryptography.RandomNumberGenerator.GetBytes length
        Assert.Equal<byte array>(bytes, Totp.fromBase32 (Totp.toBase32 bytes))

[<Fact>]
let ``one step of clock drift is accepted and two are not`` () =
    let now = DateTime(2026, 12, 1, 10, 0, 10, DateTimeKind.Utc)
    let step = Totp.stepAt now
    for drift in [ -1L; 0L; 1L ] do
        Assert.Equal(Some(step + drift), Totp.matchingStep rfcSecret now (Totp.codeAt rfcSecret (step + drift)))
    for drift in [ -2L; 2L ] do
        Assert.Equal(None, Totp.matchingStep rfcSecret now (Totp.codeAt rfcSecret (step + drift)))
    for junk in [ ""; "12345"; "1234567"; "éééééé" ] do
        Assert.Equal(None, Totp.matchingStep rfcSecret now junk)

[<Fact>]
let ``the setup link escapes names and the QR code has a quiet zone`` () =
    let uri = Totp.setupUri "f.example.com" "ana.b_c" rfcSecret
    Assert.StartsWith("otpauth://totp/Finance%20%28f.example.com%29:ana.b_c?secret=", uri)
    let size, path = Totp.qrPath uri
    Assert.True(size > 29)
    Assert.StartsWith("M4 4h1v1h-1z", path)
