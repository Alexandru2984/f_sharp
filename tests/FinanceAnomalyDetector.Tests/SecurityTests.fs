module SecurityTests

open System
open Xunit
open FinanceAnomalyDetector

let private allowed = Security.parseAllowedOrigins "https://f.micutu.com"

[<Theory>]
[<InlineData("https://f.micutu.com", true)>]
[<InlineData("https://F.MICUTU.COM:443", true)>]
[<InlineData("http://f.micutu.com", false)>]
[<InlineData("https://f.micutu.com:444", false)>]
[<InlineData("https://evil.micutu.com", false)>]
[<InlineData("https://f.micutu.com.evil.com", false)>]
[<InlineData("ftp://f.micutu.com", false)>]
[<InlineData("null", false)>]
[<InlineData("garbage", false)>]
[<InlineData("https://user@f.micutu.com", false)>]
[<InlineData("https://f.micutu.com/path", false)>]
let ``origin must match scheme host port and syntax`` origin expected =
    // Even a valid Referer cannot override a bad Origin.
    Assert.Equal(expected, Security.originAllowed allowed "https://forged.example" (Some origin) (Some "https://f.micutu.com/"))

[<Fact>]
let ``development fallback compares the complete request origin`` () =
    Assert.True(Security.originAllowed Set.empty "http://localhost:5000" (Some "http://localhost:5000") None)
    Assert.False(Security.originAllowed Set.empty "http://localhost:5000" (Some "http://localhost:5001") None)

[<Fact>]
let ``missing origin uses valid referer or rejects missing headers`` () =
    Assert.True(Security.originAllowed allowed "https://f.micutu.com" None (Some "https://f.micutu.com/dashboard?q=1"))
    Assert.False(Security.originAllowed allowed "https://f.micutu.com" None (Some "https://evil.micutu.com/"))
    Assert.False(Security.originAllowed allowed "https://f.micutu.com" None None)

[<Fact>]
let ``configuration preserves origins and rejects bare hosts and paths`` () =
    Assert.Contains("https://a.example.com:8443", Security.parseAllowedOrigins "https://A.Example.com:8443, https://b.example.com")
    Assert.Throws<ArgumentException>(fun () -> Security.parseAllowedOrigins "bare.host" |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> Security.parseAllowedOrigins "https://a.example.com/path" |> ignore) |> ignore
    Assert.Empty(Security.parseAllowedOrigins "")

[<Fact>]
let ``fetch metadata rejects sibling site despite a forged matching Origin`` () =
    let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext()
    ctx.Request.Scheme <- "https"
    ctx.Request.Host <- Microsoft.AspNetCore.Http.HostString "f.micutu.com"
    ctx.Request.Headers.Origin <- "https://f.micutu.com"
    ctx.Request.Headers["Sec-Fetch-Site"] <- "same-site"
    Assert.False(Security.requestOriginAllowed allowed ctx)
