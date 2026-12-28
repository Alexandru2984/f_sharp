namespace FinanceAnomalyDetector

open System
open Microsoft.AspNetCore.Http

module Security =
    /// Normalize an HTTP(S) origin, preserving scheme and effective port.
    let private originOfUrl allowPath (url: string) =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, u when (u.Scheme = "https" || u.Scheme = "http")
                       && String.IsNullOrEmpty u.UserInfo
                       && (allowPath || (u.AbsolutePath = "/" && u.Query = "" && u.Fragment = "")) ->
            Some (u.GetLeftPart(UriPartial.Authority).ToLowerInvariant())
        | _ -> None

    let originAllowed (allowedOrigins: Set<string>) (requestOrigin: string) (origin: string option) (referer: string option) =
        let permitted value =
            if Set.isEmpty allowedOrigins then Some value = originOfUrl false requestOrigin
            else Set.contains value allowedOrigins
        // An explicitly invalid or opaque Origin must never fall back to Referer.
        match origin with
        | Some value -> originOfUrl false value |> Option.exists permitted
        | None -> referer |> Option.bind (originOfUrl true) |> Option.exists permitted

    let private headerValue (ctx: HttpContext) name =
        match ctx.Request.Headers.TryGetValue(name) with
        | true, v when v.Count = 1 -> Some (string v[0])
        | true, _ -> Some "" // Reject ambiguous/multiple security headers.
        | _ -> None

    /// The client for registration and sign-in limits. One IPv6 subscriber has a
    /// whole /64, so a single address identifies nobody.
    let clientNetwork (ctx: HttpContext) =
        match ctx.Connection.RemoteIpAddress with
        | null -> "unknown"
        | addr when addr.IsIPv4MappedToIPv6 -> addr.MapToIPv4().ToString()
        | addr when addr.AddressFamily = Net.Sockets.AddressFamily.InterNetworkV6 ->
            Convert.ToHexString(addr.GetAddressBytes(), 0, 8)
        | addr -> addr.ToString()

    let isGuardedRequest (ctx: HttpContext) =
        Set.contains ctx.Request.Method (set [ "POST"; "PUT"; "DELETE"; "PATCH" ])
        && ctx.Request.Path.StartsWithSegments(PathString "/api")

    let requestOriginAllowed allowedOrigins (ctx: HttpContext) =
        let fetchSiteAllowed =
            match headerValue ctx "Sec-Fetch-Site" with
            | None | Some "same-origin" | Some "none" -> true
            | _ -> false
        fetchSiteAllowed && originAllowed allowedOrigins
            (ctx.Request.Scheme + "://" + ctx.Request.Host.Value)
            (headerValue ctx "Origin") (headerValue ctx "Referer")

    /// Invalid configuration fails at startup, never silently broadens trust.
    let parseAllowedOrigins (value: string) =
        if String.IsNullOrWhiteSpace value then Set.empty
        else
            value.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
            |> Array.map (fun part ->
                match originOfUrl false part with
                | Some origin -> origin
                | None -> invalidArg "ALLOWED_ORIGINS" "Expected comma-separated HTTP(S) origins without paths")
            |> Set.ofArray
