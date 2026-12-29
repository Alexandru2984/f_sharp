module DemoDataTests

open System
open Xunit
open FinanceAnomalyDetector

let private now = DateTime(2026, 7, 17, 12, 0, 0)
let private sample = DemoData.generate 1 now

let private asExpenses (dtos: ExpenseDto list) =
    dtos |> List.mapi (fun i d ->
        { Id = i + 1; UserId = 1; Amount = d.Amount; Currency = d.Currency; Category = d.Category
          Merchant = d.Merchant; Description = d.Description; Date = d.Date; CreatedAt = now })

[<Fact>]
let ``demo dataset is substantial and spans eight months`` () =
    Assert.True(sample.Length > 60, sprintf "got %d rows" sample.Length)
    let months = sample |> List.map (fun e -> e.Date.ToString("yyyy-MM")) |> List.distinct
    Assert.Equal(8, months.Length)

[<Fact>]
let ``demo dataset passes expense validation`` () =
    for dto in sample do
        match Validation.validateExpense dto with
        | Ok _ -> ()
        | Error errs -> failwithf "invalid demo row %A: %A" dto errs

[<Fact>]
let ``demo dataset includes a second currency`` () =
    let currencies = sample |> List.map (fun e -> e.Currency) |> List.distinct
    Assert.Contains("USD", currencies)
    Assert.Contains("EUR", currencies)

[<Fact>]
let ``demo dataset is deterministic per seed`` () =
    Assert.Equal<ExpenseDto list>(DemoData.generate 7 now, DemoData.generate 7 now)

[<Fact>]
let ``engine finds every showcase scenario in the demo data`` () =
    let detected = AnomalyEngine.detectAll (asExpenses sample)
    let codes = detected |> List.map (fun a -> a.RuleCode) |> Set.ofList
    for expected in ["DUPLICATE"; "NIGHT"; "SUB_HIKE"; "CAT_OUTLIER"] do
        Assert.True(Set.contains expected codes, sprintf "missing %s in %A" expected codes)

[<Fact>]
let ``the showcase works on any day of the year and nothing lies in the future`` () =
    for offset in 0 .. 3 .. 730 do
        let today = DateTime(2027, 1, 1, 0, 5, 0).AddDays(float offset)
        let rows = DemoData.generate offset today
        Assert.All(rows, fun e -> Assert.True(e.Date <= today))
        let found = AnomalyEngine.detectAll (asExpenses rows)
        let codes = found |> List.map (fun a -> a.RuleCode) |> Set.ofList
        for expected in ["DUPLICATE"; "NIGHT"; "SUB_HIKE"; "CAT_OUTLIER"] do
            Assert.True(Set.contains expected codes, sprintf "missing %s on %O: %A" expected today codes)
        // A demo that flags everything would show nothing.
        Assert.InRange(found |> List.distinctBy (fun a -> a.ExpenseId) |> List.length, 4, 12)
