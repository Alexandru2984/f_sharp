module ReviewTests

open System
open Xunit
open FinanceAnomalyDetector
open TestHelpers

let private now = DateTime(2026, 11, 10, 12, 0, 0)
let private d year month day = DateTime(year, month, day, 12, 0, 0)

// ---- new rules and settings ----

[<Fact>]
let ``rapid charges at one merchant are flagged once, date-only rows never`` () =
    let at minute = DateTime(2026, 11, 3, 14, 0, 0).AddMinutes(float minute)
    let burst = [ for i in 0 .. 4 -> mkExpense (i + 1) (decimal (i + 1)) "Shopping" "AppStore" (at (i * 5)) ]
    let found = AnomalyRules.detectBursts AnomalyRules.defaults burst
    Assert.Equal(4, (Assert.Single found).ExpenseId)
    Assert.Empty(AnomalyRules.detectBursts AnomalyRules.defaults [ for i in 0 .. 9 -> mkExpense (i + 1) 1m "x" "Shop" (at (i * 40)) ])
    Assert.Empty(AnomalyRules.detectBursts AnomalyRules.defaults [ for i in 0 .. 9 -> mkExpense (i + 1) 1m "x" "Shop" (DateTime(2026, 11, 3)) ])

[<Fact>]
let ``a large first charge needs history to compare with`` () =
    let everyday = [ for i in 1 .. 25 -> mkExpense i 20m "Food" "Shop" ((d 2026 10 1).AddDays(float i)) ]
    let first = mkExpense 99 150m "Shopping" "Unknown Store" (d 2026 11 2)
    let found = AnomalyRules.detectNewMerchants AnomalyRules.defaults (first :: everyday)
    Assert.Equal(99, (Assert.Single found).ExpenseId)
    Assert.Equal(20m, found.Head.Typical.Value)
    Assert.Empty(AnomalyRules.detectNewMerchants AnomalyRules.defaults (first :: List.truncate 10 everyday))
    Assert.Empty(AnomalyRules.detectNewMerchants AnomalyRules.defaults ({ first with Amount=90m } :: everyday))

[<Fact>]
let ``settings change what is found and disabled rules stay silent`` () =
    let night = mkExpense 1 10m "Food" "Bar" (DateTime(2026, 11, 3, 23, 30, 0))
    let found settings = AnomalyEngine.detectWith settings [ night ] |> List.map (fun a -> a.RuleCode)
    Assert.Empty(found AnomalyRules.defaults)
    let late = { AnomalyRules.defaults with NightStart=22; NightEnd=5 }
    Assert.Equal<string list>([ "NIGHT" ], found late)
    Assert.Empty(found { late with DisabledRules=[ "NIGHT" ] })

[<Fact>]
let ``settings outside their range are refused`` () =
    let refused s = match AnomalyRules.validateSettings s with Error _ -> true | Ok _ -> false
    let s = AnomalyRules.defaults
    Assert.False(refused s)
    for bad in [ { s with OutlierDeviations=0m }; { s with MerchantMultiple=1m }; { s with HikePercent=0 }; { s with DuplicateMinutes=100000 }
                 { s with NightStart=24 }; { s with NightEnd= -1 }; { s with NewMerchantMultiple=0m }; { s with BurstCount=1 }
                 { s with DisabledRules=[ "<script>" ] } ] do
        Assert.True(refused bad, sprintf "%A" bad)

[<Fact>]
let ``steady prices do not turn small differences into findings`` () =
    let bills = [ for i in 1 .. 12 -> mkExpense i (50m + decimal (i % 2) / 100m) "Utilities" "Power" ((d 2026 1 1).AddMonths(i - 1)) ]
    Assert.DoesNotContain(AnomalyEngine.detectAll (mkExpense 99 51m "Utilities" "Water" (d 2026 11 2) :: bills), fun a -> a.RuleCode = "CAT_OUTLIER")

[<Fact>]
let ``a shop visited every week is not a subscription`` () =
    let weekly = [ for week in 0 .. 15 -> mkExpense (week + 1) 40m "Groceries" "Market" ((d 2026 6 1).AddDays(float (7 * week))) ]
    Assert.Empty(Recurring.detect weekly)

// ---- forecast ----

[<Fact>]
let ``rent paid on the first is not multiplied over the month`` () =
    let rent = [ for m in 8 .. 11 -> mkExpense m 1000m "Housing" "Landlord" (d 2026 m 1) ]
    let gym = [ for m in 8 .. 10 -> mkExpense (m * 100) 30m "Health" "Gym" (d 2026 m 20) ]
    let food = [ for day in 0 .. 100 -> mkExpense (1000 + day) 10m "Food" (sprintf "Shop %d" (day % 7)) (now.Date.AddDays(-float day)) ]
    let result = Insights.compute now "USD" (rent @ gym @ food)
    // 1,000 rent + 30 gym still due + 30 days at 10.
    Assert.InRange(result.ProjectedTotal, 1325m, 1335m)

// ---- budgets ----

[<Fact>]
let ``budget pace tells the day a limit is reached`` () =
    let food = [ for day in 1 .. 10 -> mkExpense day 10m "Food" (sprintf "Shop %d" day) (d 2026 11 day) ]
    let budget limit : Budget = { UserId=1; Category="Food"; LimitAmount=limit; Currency="USD" }
    let pace limit = Review.budgetPaces now "USD" [ budget limit ] food |> List.exactlyOne
    Assert.Equal(100m, (pace 150m).Spent)
    Assert.Equal(300m, (pace 150m).Projected)
    Assert.Equal(Some(DateTime(2026, 11, 16)), (pace 150m).ExhaustedOn)
    Assert.Equal(None, (pace 400m).ExhaustedOn)
    Assert.Equal(None, (pace 90m).ExhaustedOn)
    Assert.Empty(Review.budgetPaces now "EUR" [ budget 150m ] food)

[<Fact>]
let ``budget suggestions come from complete months without a limit`` () =
    let spend = [ mkExpense 1 90m "Food" "A" (d 2026 8 5); mkExpense 2 110m "Food" "A" (d 2026 9 5); mkExpense 3 101m "Food" "A" (d 2026 10 5)
                  mkExpense 4 900m "Food" "A" (d 2026 11 5); mkExpense 5 70m "Once" "B" (d 2026 10 5) ]
    let s = Assert.Single(Review.budgetSuggestions now "USD" [] spend)
    Assert.Equal(("Food", 110m, 101m), (s.category, s.limit, s.typical))
    Assert.Empty(Review.budgetSuggestions now "USD" [ { UserId=1; Category="Food"; LimitAmount=1m; Currency="USD" } ] spend)

// ---- year, cash flow, merchants ----

[<Fact>]
let ``the year counts quiet days only since the first record`` () =
    let items = [ mkExpense 1 10m "Food" "A" (d 2026 11 1); mkExpense 2 30m "Fun" "B" (d 2026 11 5); mkExpense 3 7m "Food" "A" (d 2025 3 1) ]
    let report = Review.year now 2026 "USD" [] items
    Assert.Equal((40m, 7m, 2), (report.total, report.previousTotal, report.count))
    Assert.Equal("Thursday", report.busiestWeekday.Value)
    let fresh = Review.year now 2026 "USD" [] (List.truncate 2 items)
    Assert.Equal((8, 5, Some "2026-11-10"), (fresh.noSpendDays, fresh.longestNoSpendStreak, fresh.longestNoSpendEnd))
    let empty = Review.year now 2020 "USD" [] items
    Assert.Equal((0m, 0, 0), (empty.total, empty.noSpendDays, empty.longestNoSpendStreak))

[<Fact>]
let ``cash flow covers twelve months in one currency`` () =
    let income : Income list = [ { Id=1; Amount=500m; Currency="USD"; Source="Pay"; Note=""; Date=d 2026 11 1 }; { Id=2; Amount=9m; Currency="EUR"; Source="Pay"; Note=""; Date=d 2026 11 1 } ]
    let months = Review.cashflow now "USD" income [ mkExpense 1 120m "Food" "A" (d 2026 11 2); mkExpense 2 5m "Food" "A" (d 2020 1 1) ]
    Assert.Equal(12, months.Length)
    let last = List.last months
    Assert.Equal(("2026-11", 500m, 120m, 380m), (last.month, last.income, last.spent, last.net))

[<Fact>]
let ``merchant detail summarises one merchant only`` () =
    let items = [ mkExpense 1 10m "Food" "A" (d 2026 10 1); mkExpense 2 30m "Food" "A" (d 2026 11 1); mkExpense 3 99m "Food" "B" (d 2026 11 1) ]
    let detail = (Review.merchant now "USD" "A" items).Value
    Assert.Equal((2, 40m, 20m, 10m, 30m), (detail.count, detail.total, detail.average, detail.smallest, detail.largest))
    Assert.True((Review.merchant now "USD" "C" items).IsNone)

// ---- calendar ----

[<Fact>]
let ``calendar files escape names and fold long lines`` () =
    let name = "Café; 50%, " + String('ș', 60) + "\r\nEND:VCALENDAR"
    let payment : Recurring.RecurringTransaction =
        { (Recurring.detect [ for m in 9 .. 11 -> mkExpense m 20m "x" "A" (d 2026 m 3) ]).Head with Merchant=name }
    let file = Review.calendarFile now [ payment ]
    let lines = file.Split("\r\n")
    Assert.All(lines, fun line -> Assert.True(Text.Encoding.UTF8.GetByteCount line <= 75))
    Assert.Equal(1, lines |> Array.filter ((=) "END:VCALENDAR") |> Array.length)
    Assert.Equal(3, lines |> Array.filter ((=) "BEGIN:VEVENT") |> Array.length)
    Assert.Contains("DTSTART;VALUE=DATE:20261203", lines)
    Assert.Contains("Café\\; 50%\\, ", file.Replace("\r\n ", ""))

// ---- playground ----

[<Fact>]
let ``the public try-it-out runs the real rules`` () =
    let probe merchant amount hour twice : Playground.Probe = { Merchant=merchant; Amount=amount; Hour=hour; Twice=twice }
    let codes p = match Playground.check p with Ok found -> found |> List.map (fun f -> f.ruleCode) | Error e -> failwith e
    Assert.Empty(codes (probe "Corner Market" 45m 18 false))
    Assert.Contains("DUPLICATE", codes (probe "Corner Market" 45m 18 true))
    Assert.Contains("NIGHT", codes (probe "Luna Bistro" 30m 3 false))
    Assert.Contains("CAT_OUTLIER", codes (probe "Corner Market" 400m 18 false))
    Assert.Contains("MERCHANT_SPIKE", codes (probe "Luna Bistro" 400m 18 false))
    Assert.Contains("SUB_HIKE", codes (probe "Streamly" 15.99m 9 false))
    Assert.Contains("NEW_MERCHANT", codes (probe "Nordlicht Audio" 320m 15 false))
    for bad in [ probe "Evil" 5m 1 false; probe null 5m 1 false; probe "Streamly" 0m 1 false; probe "Streamly" 5m 24 false ] do
        Assert.True((match Playground.check bad with Error _ -> true | Ok _ -> false))
