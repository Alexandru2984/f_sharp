namespace FinanceAnomalyDetector

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open Microsoft.AspNetCore.DataProtection

module CSharpIntegration =
    [<Literal>]
    let Endpoint = "https://expenses.micutu.com/api/integrations/finance/subscriptions"
    [<Literal>]
    let MaxSnapshotBytes = 4 * 1024 * 1024

    type PlannedPayment = {
        SourceId : string; Name : string; Cost : decimal; Currency : string
        DueDate : DateTime; MatchedExpenseId : int option
    }
    type PlanningAlert = {
        SourceId : string; Kind : string; Severity : string; Message : string
    }
    type PlanningSummary = {
        Currency : string; MonthlyEquivalent : decimal; AnnualEquivalent : decimal
        RemainingThisMonth : decimal; Upcoming : PlannedPayment list
        Alerts : PlanningAlert list; ActiveCount : int
    }
    type Failure = { Status : int; Code : string; Message : string }
    type ConnectorState = {
        Available : bool; Connected : bool; State : string
        LastSyncedAt : DateTime option; TokenExpiresAt : DateTime option
        SubscriptionCount : int
    }
    type ConnectorView = {
        Connection : ConnectorState; Summary : PlanningSummary; Subscriptions : PlannedSubscription list
    }

    let enabled () = Environment.GetEnvironmentVariable("CSHARP_INTEGRATION_ENABLED") = "true"
    let validToken (value: string) =
        not (isNull value) && value.Length = 47 && value.StartsWith("fin_", StringComparison.Ordinal)
        && (value.Substring(4) |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_'))

    let validateSnapshot (now: DateTime) (snapshot: CSharpSnapshot) =
        if isNull (box snapshot) || snapshot.SchemaVersion <> 1 || isNull (box snapshot.Subscriptions) then
            Error "Unsupported or missing subscription snapshot"
        elif snapshot.Subscriptions.Length > 5000 then Error "Snapshot exceeds 5000 subscriptions"
        elif snapshot.GeneratedAt < now.AddMinutes(-10.0) || snapshot.GeneratedAt > now.AddMinutes(10.0)
             || snapshot.TokenExpiresAt <= now || snapshot.TokenExpiresAt > now.AddDays(91.0) then
            Error "Snapshot timestamps or token expiry are invalid"
        else
            let normalize (s: PlannedSubscription) =
                match Guid.TryParse s.SourceId with
                | true, id when id <> Guid.Empty
                    && not (String.IsNullOrWhiteSpace s.Name) && s.Name.Length <= 100
                    && s.Cost >= 0m && s.Cost <= 1000000m
                    && not (isNull s.Currency) && System.Text.RegularExpressions.Regex.IsMatch(s.Currency, @"\A[A-Za-z]{3}\z")
                    && (s.BillingPeriod = "Monthly" || s.BillingPeriod = "Yearly")
                    && s.NextBillingDate.Year >= 1900 && s.NextBillingDate.Year <= 2100
                    && (isNull s.Category || s.Category.Length <= 100)
                    && s.UpdatedAt.Year >= 1900 && s.UpdatedAt <= now.AddMinutes(10.0) ->
                    Some { s with SourceId=id.ToString("D"); Name=s.Name.Trim(); Currency=s.Currency.ToUpperInvariant(); Category=if String.IsNullOrWhiteSpace s.Category then "Uncategorized" else s.Category.Trim() }
                | _ -> None
            let valid = snapshot.Subscriptions |> List.choose (fun s -> if isNull (box s) then None else normalize s)
            if valid.Length <> snapshot.Subscriptions.Length then Error "Snapshot contains invalid subscription data"
            elif (valid |> List.distinctBy (fun s -> s.SourceId)).Length <> valid.Length then Error "Snapshot contains duplicate subscription IDs"
            else Ok { snapshot with Subscriptions=valid }

    /// Add periods from the original anchor, preserving month-end and leap-year behavior.
    let datesBetween (period: string) (anchor: DateTime) (first: DateTime) (last: DateTime) =
        let anchor = anchor.Date
        let index =
            if period = "Yearly" then max 0 (first.Year - anchor.Year - 1)
            else max 0 ((first.Year-anchor.Year)*12 + first.Month-anchor.Month - 1)
        [0..3] |> List.map (fun offset ->
            if period = "Yearly" then anchor.AddYears(index+offset) else anchor.AddMonths(index+offset))
        |> List.filter (fun date -> date >= first.Date && date <= last.Date)

    let compute (now: DateTime) currency (subscriptions: PlannedSubscription list) (prices: IntegrationPriceAlert list) (expenses: Expense list) =
        let active = subscriptions |> List.filter (fun s -> s.IsActive && s.Currency=currency)
        let monthly = active |> List.sumBy (fun s -> if s.BillingPeriod="Yearly" then s.Cost/12m else s.Cost)
        let first = now.Date
        let monthEnd = DateTime(now.Year,now.Month,DateTime.DaysInMonth(now.Year,now.Month))
        let horizon = max monthEnd (first.AddDays 30.0)
        let expenseIndex = System.Collections.Generic.Dictionary<DateTime * string * string * decimal, System.Collections.Generic.Queue<int>>()
        let key date currency (merchant: string) cost = date, currency, merchant.ToUpperInvariant(), cost
        for e in expenses |> List.distinctBy(fun e -> e.Id) |> List.sortBy(fun e -> e.Id) do
            if e.Date.Date <= now.Date then
                let k = key e.Date.Date e.Currency e.Merchant e.Amount
                match expenseIndex.TryGetValue k with
                | true, queue -> queue.Enqueue e.Id
                | _ ->
                    let queue = System.Collections.Generic.Queue<int>()
                    queue.Enqueue e.Id
                    expenseIndex.Add(k,queue)
        let matchExpense (s: PlannedSubscription) date =
            match expenseIndex.TryGetValue(key date s.Currency s.Name s.Cost) with
            | true, queue when queue.Count>0 -> Some (queue.Dequeue())
            | _ -> None
        let upcoming =
            active |> List.sortBy (fun s -> s.SourceId) |> List.collect (fun s ->
                datesBetween s.BillingPeriod s.NextBillingDate first horizon |> List.map (fun date ->
                    { SourceId=s.SourceId; Name=s.Name; Cost=s.Cost; Currency=s.Currency; DueDate=date; MatchedExpenseId=matchExpense s date }))
            |> List.sortBy (fun p -> p.DueDate,p.Name,p.SourceId)
        let dueSoon =
            upcoming |> List.filter (fun p -> p.DueDate<=first.AddDays(7.0) && p.MatchedExpenseId.IsNone)
            |> List.map (fun p -> { SourceId=p.SourceId; Kind="due-soon"; Severity="low"; Message=sprintf "%s: %.2M %s scheduled on %s." p.Name p.Cost p.Currency (p.DueDate.ToString("yyyy-MM-dd")) })
        let overdue =
            active
            |> List.sortBy(fun s -> s.SourceId)
            |> List.filter (fun s -> s.NextBillingDate.Date < first && (matchExpense s s.NextBillingDate.Date).IsNone)
            |> List.map (fun s ->
                { SourceId=s.SourceId; Kind="source-overdue"; Severity="medium"
                  Message=sprintf "%s still has %s as its next billing date in C#. Check the payment and update the source schedule." s.Name (s.NextBillingDate.ToString("yyyy-MM-dd")) })
        let priceAlerts =
            prices |> List.filter (fun p -> p.Currency=currency) |> List.map (fun p ->
            { SourceId=p.SourceId; Kind="price-increase"; Severity="high"; Message=sprintf "%s increased from %.2M to %.2M %s in C#." p.Name p.OldCost p.NewCost p.Currency })
        { Currency=currency; MonthlyEquivalent=Math.Round(monthly,2); AnnualEquivalent=Math.Round(monthly*12m,2)
          RemainingThisMonth=upcoming |> List.filter(fun p -> p.DueDate<=monthEnd && p.MatchedExpenseId.IsNone) |> List.sumBy(fun p -> p.Cost)
          Upcoming=upcoming |> List.filter(fun p -> p.DueDate<=first.AddDays(30.0))
          Alerts=priceAlerts@overdue@dueSoon; ActiveCount=active.Length }

    let private resolveCurrency userId currencyOpt (subscriptions: PlannedSubscription list) (expenses: Expense list) =
        currencyOpt |> Option.defaultWith(fun () ->
          match (Storage.getPreferences userId).Currency with
          | preferred when preferred <> "" -> preferred
          | _ ->
            let currencies = if expenses.IsEmpty then subscriptions |> List.filter(fun s -> s.IsActive) |> List.map(fun s -> s.Currency) else expenses |> List.map(fun e -> e.Currency)
            if currencies.IsEmpty then "USD" else currencies |> List.countBy id |> List.sortBy(fun (c,n) -> -n,c) |> List.head |> fst)

    let viewOf userId currencyOpt (expenses: Expense list) =
        let subscriptions = Storage.getPlannedSubscriptions userId
        let connection = Storage.getCSharpConnection userId
        let currency = resolveCurrency userId currencyOpt subscriptions expenses
        let state = connection |> Option.map(fun c -> if c.TokenExpiresAt<=DateTime.UtcNow then "token-expired" else c.Status) |> Option.defaultValue "disconnected"
        { Connection={ Available=enabled(); Connected=connection.IsSome; State=state
                       LastSyncedAt=connection |> Option.map(fun c -> DateTime.SpecifyKind(c.LastSyncedAt,DateTimeKind.Utc))
                       TokenExpiresAt=connection |> Option.map(fun c -> DateTime.SpecifyKind(c.TokenExpiresAt,DateTimeKind.Utc))
                       SubscriptionCount=subscriptions.Length }
          Summary=compute (Clock.now userId) currency subscriptions (Storage.getIntegrationPriceAlerts userId) expenses
          Subscriptions=subscriptions }

    let view userId currencyOpt = viewOf userId currencyOpt (Storage.getExpenseHistory userId)

    let createHttpClient () =
        let handler = new SocketsHttpHandler(UseProxy=false,UseCookies=false,AllowAutoRedirect=false,MaxConnectionsPerServer=2,ConnectTimeout=TimeSpan.FromSeconds(3.0),PooledConnectionLifetime=TimeSpan.FromMinutes(5.0))
        handler.ConnectCallback <- fun context ct -> ValueTask<Stream>(task {
            if context.DnsEndPoint.Host <> "expenses.micutu.com" || context.DnsEndPoint.Port <> 443 then
                invalidOp "Connector destination is not allowed"
            let socket = new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp)
            try
                do! socket.ConnectAsync(IPEndPoint(IPAddress.Loopback,443),ct)
                return new NetworkStream(socket,true) :> Stream
            with ex -> socket.Dispose(); return raise ex
        })
        // Default certificate/SNI validation remains enabled for expenses.micutu.com.
        new HttpClient(handler,Timeout=TimeSpan.FromSeconds(10.0))

    let private client = lazy (createHttpClient())
    let fetchSnapshot (http: HttpClient) (ct: CancellationToken) token = task {
        use timeout = CancellationTokenSource.CreateLinkedTokenSource(ct)
        timeout.CancelAfter(TimeSpan.FromSeconds(10.0))
        use request = new HttpRequestMessage(HttpMethod.Get,Endpoint)
        request.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer",token)
        use! response = http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token)
        if response.StatusCode=HttpStatusCode.Unauthorized || response.StatusCode=HttpStatusCode.Forbidden then
            return Error { Status=424; Code="token-rejected"; Message="C# rejected the integration token. Create a new token or check its expiry." }
        elif not response.IsSuccessStatusCode then
            return Error { Status=502; Code="upstream-unavailable"; Message="The C# connector is unavailable. The previous snapshot is kept." }
        elif response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value>int64 MaxSnapshotBytes then
            return Error { Status=502; Code="invalid-snapshot"; Message="C# returned an oversized snapshot." }
        else
            use! stream = response.Content.ReadAsStreamAsync(timeout.Token)
            use body = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 8192
            let mutable finished = false
            let mutable tooLarge = false
            while not finished && not tooLarge do
                let! count = stream.ReadAsync(buffer.AsMemory(),timeout.Token)
                if count=0 then finished <- true
                elif body.Length+int64 count>int64 MaxSnapshotBytes then tooLarge <- true
                else body.Write(buffer,0,count)
            if tooLarge then return Error { Status=502; Code="invalid-snapshot"; Message="C# returned an oversized snapshot." }
            else
                try
                    let snapshot = JsonSerializer.Deserialize<CSharpSnapshot>(body.ToArray(),JsonSerializerOptions(PropertyNameCaseInsensitive=true))
                    match validateSnapshot DateTime.UtcNow snapshot with
                    | Ok valid -> return Ok valid
                    | Error _ -> return Error { Status=502; Code="invalid-snapshot"; Message="C# returned an invalid subscription snapshot. Nothing was replaced." }
                with :? JsonException -> return Error { Status=502; Code="invalid-snapshot"; Message="C# returned invalid JSON. Nothing was replaced." }
    }

    let private gates = ConcurrentDictionary<int,SemaphoreSlim>()
    let private protector (provider: IDataProtectionProvider) userId = provider.CreateProtector("Finance.CSharpConnector.v1").CreateProtector("user:" + string userId)
    let synchronize (provider: IDataProtectionProvider) ct userId (newToken: string option) = task {
        let failure status code message = Error { Status=status; Code=code; Message=message }
        if not (enabled()) then return failure 503 "disabled" "The C# connector has not been enabled."
        else
            let gate = gates.GetOrAdd(userId,fun _ -> new SemaphoreSlim(1,1))
            let! acquired = gate.WaitAsync(0,ct)
            if not acquired then return failure 409 "busy" "A synchronization is already running."
            else
                try
                    let previous = Storage.getCSharpConnection userId
                    let now = DateTime.UtcNow
                    if newToken.IsNone && previous.IsNone then return failure 400 "disconnected" "Connect your C# account first."
                    elif newToken.IsNone && (now-previous.Value.LastAttemptAt).TotalSeconds<30.0 then
                        return failure 429 "cooldown" "Wait 30 seconds between synchronizations."
                    elif newToken |> Option.exists(validToken >> not) then return failure 400 "invalid-token" "Expected a personal Finance token beginning with fin_."
                    else
                        try
                            let token = newToken |> Option.defaultWith(fun () -> protector provider userId |> fun p -> p.Unprotect(previous.Value.TokenCiphertext))
                            let! result = fetchSnapshot client.Value ct token
                            match result with
                            | Ok snapshot ->
                                Storage.saveCSharpSnapshot userId ((protector provider userId).Protect(token)) snapshot now
                                return Ok ()
                            | Error error ->
                                if newToken.IsNone then Storage.markCSharpSyncFailure userId error.Code now
                                return Error error
                        with
                        | :? OperationCanceledException ->
                            if newToken.IsNone then Storage.markCSharpSyncFailure userId "timeout" now
                            return failure 504 "timeout" "C# did not respond in time. The previous snapshot is kept."
                        | :? System.Security.Cryptography.CryptographicException ->
                            Storage.markCSharpSyncFailure userId "credential-unavailable" now
                            return failure 400 "credential-unavailable" "Reconnect the account: the saved token cannot be unlocked."
                        | :? HttpRequestException ->
                            if newToken.IsNone then Storage.markCSharpSyncFailure userId "upstream-unavailable" now
                            return failure 502 "upstream-unavailable" "C# is unreachable. The previous snapshot is kept."
                finally gate.Release() |> ignore
    }

    let disconnect userId = task {
        let gate = gates.GetOrAdd(userId,fun _ -> new SemaphoreSlim(1,1))
        do! gate.WaitAsync()
        try Storage.disconnectCSharp userId
        finally gate.Release() |> ignore
    }
