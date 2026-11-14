module CSharpIntegrationTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open Xunit
open FinanceAnomalyDetector
open TestHelpers

let private now = DateTime(2026,11,14,12,0,0,DateTimeKind.Utc)
let private planned id cost currency period date : PlannedSubscription =
    { SourceId=Guid(id,0s,0s,Array.zeroCreate 8).ToString("D"); Name=sprintf "Subscription%d" id
      Cost=cost; Currency=currency; BillingPeriod=period; NextBillingDate=date
      Category="Services"; IsActive=true; UpdatedAt=now.AddDays(-1.0) }
let private snapshot items : CSharpSnapshot =
    { SchemaVersion=1; GeneratedAt=now; TokenExpiresAt=now.AddDays(30.0); Subscriptions=items }

type private StubHandler(reply: HttpRequestMessage -> HttpResponseMessage) =
    inherit HttpMessageHandler()
    override _.SendAsync(request,_) = Task.FromResult(reply request)

[<Fact>]
let ``snapshot validation rejects duplicate IDs and malformed financial data atomically`` () =
    let item = planned 1 12m "EUR" "Monthly" (DateTime(2026,11,20))
    Assert.True(Result.isOk (CSharpIntegration.validateSnapshot now (snapshot [item])))
    for invalid in [
        snapshot [item;item]
        snapshot [{ item with Cost = -1m }]
        snapshot [{ item with Currency="EURO" }]
        snapshot [{ item with BillingPeriod="Daily" }]
        snapshot [{ item with NextBillingDate=DateTime.MinValue }]
        { snapshot [item] with SchemaVersion=2 }
        { snapshot [item] with TokenExpiresAt=now }
        { snapshot [item] with GeneratedAt=now.AddHours(-1.0) } ] do
        Assert.True(Result.isError (CSharpIntegration.validateSnapshot now invalid))
    Assert.True(Result.isError (CSharpIntegration.validateSnapshot now Unchecked.defaultof<CSharpSnapshot>))

[<Fact>]
let ``monthly dates preserve original month end and annual dates preserve leap anchors`` () =
    let monthly = CSharpIntegration.datesBetween "Monthly" (DateTime(2026,1,31)) (DateTime(2026,2,1)) (DateTime(2026,3,31))
    Assert.Equal<DateTime list>([DateTime(2026,2,28);DateTime(2026,3,31)],monthly)
    let annual = CSharpIntegration.datesBetween "Yearly" (DateTime(2024,2,29)) (DateTime(2028,1,1)) (DateTime(2028,12,31))
    Assert.Equal<DateTime list>([DateTime(2028,2,29)],annual)

[<Fact>]
let ``annual payments enter cashflow whole while monthly equivalents remain separate by currency`` () =
    let items = [
        planned 1 120m "EUR" "Yearly" (DateTime(2026,11,20))
        planned 2 15m "EUR" "Monthly" (DateTime(2026,11,18))
        planned 3 999m "RON" "Monthly" (DateTime(2026,11,18))
        { planned 4 999m "EUR" "Monthly" (DateTime(2026,11,18)) with IsActive=false } ]
    let result = CSharpIntegration.compute now "EUR" items [] []
    Assert.Equal(25m,result.MonthlyEquivalent)
    Assert.Equal(300m,result.AnnualEquivalent)
    Assert.Equal(135m,result.RemainingThisMonth)
    Assert.Equal(2,result.ActiveCount)

[<Fact>]
let ``only one planned payment can match an actual expense and recorded sums are never duplicated`` () =
    let first = planned 1 10m "EUR" "Monthly" now.Date
    let second = { first with SourceId=Guid.NewGuid().ToString("D") }
    let expense = { mkExpense 1 10m "Services" first.Name now with Currency="EUR" }
    let result = CSharpIntegration.compute now "EUR" [first;second] [] [expense]
    Assert.Equal(10m,result.RemainingThisMonth)
    Assert.Equal(1,result.Upcoming |> List.filter(fun p -> p.MatchedExpenseId.IsSome) |> List.length)

[<Fact>]
let ``planned records produce distinct upcoming overdue and price alerts`` () =
    let item = planned 1 20m "EUR" "Monthly" (DateTime(2026,11,10))
    let price : IntegrationPriceAlert = { SourceId=item.SourceId; Name=item.Name; OldCost=15m; NewCost=20m; Currency="EUR"; DetectedAt=now }
    let result = CSharpIntegration.compute now "EUR" [item] [price] []
    Assert.Contains(result.Alerts,fun a -> a.Kind="source-overdue")
    Assert.Contains(result.Alerts,fun a -> a.Kind="price-increase")

[<Fact>]
let ``dedicated token format rejects session tokens whitespace and URL payloads`` () =
    Assert.True(CSharpIntegration.validToken ("fin_"+String.replicate 43 "a"))
    for invalid in [null;"";"eyJ.normal.jwt";"https://evil.test/";"fin_"+String.replicate 43 " "] do
        Assert.False(CSharpIntegration.validToken invalid)

[<Fact>]
let ``HTTP fetch uses a fixed destination and validates the actual snapshot contract`` () = task {
    let liveNow=DateTime.UtcNow
    let payload = { snapshot [planned 1 12m "EUR" "Monthly" liveNow.Date] with GeneratedAt=liveNow; TokenExpiresAt=liveNow.AddDays(30.0) }
    use handler = new StubHandler(fun request ->
        Assert.Equal(CSharpIntegration.Endpoint,request.RequestUri.AbsoluteUri)
        Assert.Equal(HttpMethod.Get,request.Method)
        Assert.Equal("Bearer",request.Headers.Authorization.Scheme)
        new HttpResponseMessage(HttpStatusCode.OK,Content=new StringContent(JsonSerializer.Serialize(payload))))
    use client = new HttpClient(handler)
    let! result = CSharpIntegration.fetchSnapshot client CancellationToken.None ("fin_"+String.replicate 43 "a")
    match result with
    | Ok valid -> Assert.Single(valid.Subscriptions) |> ignore
    | Error error -> failwith error.Message
}

[<Theory>]
[<InlineData(401,424)>]
[<InlineData(403,424)>]
[<InlineData(302,502)>]
[<InlineData(500,502)>]
let ``upstream auth failures never expire the separate FSharp session`` status expected = task {
    use handler = new StubHandler(fun _ -> new HttpResponseMessage(enum<HttpStatusCode> status))
    use client = new HttpClient(handler)
    let! result = CSharpIntegration.fetchSnapshot client CancellationToken.None "fin_example"
    match result with
    | Error failure -> Assert.Equal(expected,failure.Status)
    | Ok _ -> failwith "Expected rejection"
}

[<Fact>]
let ``oversized upstream bodies and invalid JSON fail without accepting partial data`` () = task {
    for body in ["<html>error</html>"; String.replicate (CSharpIntegration.MaxSnapshotBytes+1) "x"] do
        use handler = new StubHandler(fun _ -> new HttpResponseMessage(HttpStatusCode.OK,Content=new StringContent(body)))
        use client = new HttpClient(handler)
        let! result = CSharpIntegration.fetchSnapshot client CancellationToken.None "fin_example"
        Assert.True(Result.isError result)
}

[<Fact>]
let ``missing cost and activity fields cannot silently become free inactive subscriptions`` () = task {
    let liveNow=DateTime.UtcNow
    let payload = { snapshot [planned 1 12m "EUR" "Monthly" liveNow.Date] with GeneratedAt=liveNow; TokenExpiresAt=liveNow.AddDays(30.0) }
    for name in ["Cost";"IsActive"] do
        let tree = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(payload))
        (tree["Subscriptions"][0]).AsObject().Remove(name) |> ignore
        use handler = new StubHandler(fun _ -> new HttpResponseMessage(HttpStatusCode.OK,Content=new StringContent(tree.ToJsonString())))
        use client = new HttpClient(handler)
        let! result = CSharpIntegration.fetchSnapshot client CancellationToken.None "fin_example"
        Assert.True(Result.isError result)
}
