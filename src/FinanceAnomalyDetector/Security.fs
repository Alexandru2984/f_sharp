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

    /// Coarse labels for the account's session list: enough to recognise a
    /// device, not enough to track a person.
    let describeNetwork (address: Net.IPAddress) =
        match address with
        | null -> "unknown"
        | a ->
            let a = if a.IsIPv4MappedToIPv6 then a.MapToIPv4() else a
            let bytes = a.GetAddressBytes()
            if bytes.Length = 4 then sprintf "%d.%d.%d.*" bytes[0] bytes[1] bytes[2]
            else sprintf "%x:%x:%x::*" (int bytes[0] * 256 + int bytes[1]) (int bytes[2] * 256 + int bytes[3]) (int bytes[4] * 256 + int bytes[5])

    let describeClient (userAgent: string) =
        let find options = options |> List.tryFind (fun (marker: string, _) -> userAgent.Contains(marker, StringComparison.Ordinal)) |> Option.map snd
        let browser = find ["Edg", "Edge"; "OPR/", "Opera"; "SamsungBrowser", "Samsung Internet"; "Firefox/", "Firefox"; "FxiOS", "Firefox"; "CriOS", "Chrome"; "Chrome/", "Chrome"; "Safari/", "Safari"]
        let system = find ["Android", "Android"; "iPhone", "iPhone"; "iPad", "iPad"; "Windows", "Windows"; "Mac OS X", "macOS"; "CrOS", "ChromeOS"; "Linux", "Linux"]
        match browser, system with
        | Some b, Some s -> b + " on " + s
        | Some one, None | None, Some one -> one
        | _ -> "Unknown client"

    /// Counts attempts per key in a fixed window. An attempt is counted before
    /// it is checked, so parallel guesses cannot slip through together.
    type AttemptLimiter(limit: int, window: TimeSpan) =
        let entries = System.Collections.Generic.Dictionary<string, struct (int * DateTime)>()
        /// None when the attempt may proceed, otherwise the time left to wait.
        member _.TryTake(key: string, now: DateTime) =
            lock entries (fun () ->
                if entries.Count > 20000 then
                    for old in entries |> Seq.filter (fun e -> let struct (_, until) = e.Value in until <= now) |> Seq.map (fun e -> e.Key) |> List.ofSeq do
                        entries.Remove old |> ignore
                match entries.TryGetValue key with
                | true, struct (count, until) when until > now ->
                    if count >= limit then Some (until - now)
                    else entries[key] <- struct (count + 1, until); None
                | _ -> entries[key] <- struct (1, now + window); None)
        member _.Clear(key: string) = lock entries (fun () -> entries.Remove key |> ignore)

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
