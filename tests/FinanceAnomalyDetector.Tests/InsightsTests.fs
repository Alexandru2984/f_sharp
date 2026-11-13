module InsightsTests

open System
open Xunit
open FinanceAnomalyDetector
open TestHelpers

[<Fact>]
let ``forecast uses elapsed days excludes future transactions and separates currencies`` () =
    let now = DateTime(2026,6,10,12,0,0)
    let expenses = [
        mkExpense 1 100m "Food" "Shop" (DateTime(2026,6,1))
        mkExpense 2 50m "Food" "Shop" (DateTime(2026,5,1))
        mkExpense 3 999m "Food" "Shop" (DateTime(2026,6,11))
        { mkExpense 4 999m "Food" "Shop" now with Currency="EUR" } ]
    let result = Insights.compute now "USD" expenses
    Assert.Equal(100m,result.SpentToDate)
    Assert.Equal(10m,result.DailyAverage)
    Assert.Equal(300m,result.ProjectedTotal)
    Assert.Equal(Some 100m,result.ChangePercent)
    Assert.Equal(9,result.NoSpendingDays)
    Assert.Equal(20,result.DaysRemaining)
    Assert.Equal(100m,(List.last result.Daily).Cumulative)

[<Fact>]
let ``empty accounts and short previous months produce valid comparisons`` () =
    let result = Insights.compute (DateTime(2026,3,31)) "RON" []
    Assert.Equal(None,result.ChangePercent)
    Assert.Equal(0m,result.ProjectedTotal)
    Assert.Equal(31,result.NoSpendingDays)
    Assert.Equal(0,result.DaysRemaining)

[<Fact>]
let ``stale recurring charges do not inflate current commitments`` () =
    let expenses = [1..3] |> List.map(fun month -> mkExpense month 20m "App" "Old" (DateTime(2026,month,1)))
    let result = Insights.compute (DateTime(2026,11,1)) "USD" expenses
    Assert.Equal(0m,result.RecurringMonthly)
    Assert.Empty(result.Upcoming)
