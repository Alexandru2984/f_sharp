namespace FinanceAnomalyDetector

open System
open System.Buffers.Binary
open System.Security.Cryptography
open System.Text

/// Time-based one-time codes as every authenticator app implements them:
/// RFC 6238 with HMAC-SHA1, 30-second steps and six digits.
module Totp =
    [<Literal>]
    let private Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"

    let toBase32 (bytes: byte array) =
        let output = StringBuilder()
        let mutable buffer = 0
        let mutable bits = 0
        for b in bytes do
            buffer <- (buffer <<< 8) ||| int b
            bits <- bits + 8
            while bits >= 5 do
                bits <- bits - 5
                output.Append(Alphabet[(buffer >>> bits) &&& 31]) |> ignore
            buffer <- buffer &&& ((1 <<< bits) - 1)
        if bits > 0 then output.Append(Alphabet[(buffer <<< (5 - bits)) &&& 31]) |> ignore
        output.ToString()

    let fromBase32 (text: string) =
        let output = ResizeArray<byte>()
        let mutable buffer = 0
        let mutable bits = 0
        for c in text do
            buffer <- (buffer <<< 5) ||| Alphabet.IndexOf c
            bits <- bits + 5
            if bits >= 8 then
                bits <- bits - 8
                output.Add(byte (buffer >>> bits))
                buffer <- buffer &&& ((1 <<< bits) - 1)
        output.ToArray()

    let newSecret () = RandomNumberGenerator.GetBytes 20 |> toBase32

    let stepAt (time: DateTime) = int64 (time - DateTime.UnixEpoch).TotalSeconds / 30L

    let codeAt (secret: string) (step: int64) =
        let message = Array.zeroCreate<byte> 8
        BinaryPrimitives.WriteInt64BigEndian(message, step)
        let hash = HMACSHA1.HashData(fromBase32 secret, message)
        let offset = int hash[19] &&& 15
        let number = BinaryPrimitives.ReadInt32BigEndian(ReadOnlySpan(hash, offset, 4)) &&& 0x7fffffff
        (number % 1000000).ToString "D6"

    /// The step a code belongs to, allowing one step of clock drift either way.
    let matchingStep secret (now: DateTime) (code: string) =
        let current = stepAt now
        [ current; current - 1L; current + 1L ]
        |> List.filter (fun step ->
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(codeAt secret step), Encoding.UTF8.GetBytes code))
        |> List.tryHead

    let setupUri (host: string) (username: string) secret =
        let issuer = Uri.EscapeDataString("Finance (" + host + ")")
        sprintf "otpauth://totp/%s:%s?secret=%s&issuer=%s" issuer (Uri.EscapeDataString username) secret issuer

    /// The QR code as one SVG path on a square grid of the returned size.
    let qrPath (text: string) =
        use generator = new QRCoder.QRCodeGenerator()
        use data = generator.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M)
        let path = StringBuilder()
        data.ModuleMatrix |> Seq.iteri (fun y row ->
            for x in 0 .. row.Count - 1 do
                if row[x] then path.Append('M').Append(x).Append(' ').Append(y).Append("h1v1h-1z") |> ignore)
        data.ModuleMatrix.Count, path.ToString()
