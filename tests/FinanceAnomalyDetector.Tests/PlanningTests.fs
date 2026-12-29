module PlanningTests

open System
open Xunit
open FinanceAnomalyDetector

let private today = DateTime(2026, 12, 15)
let private goal target deadline : Goal =
    { Id=1; Name="Trip"; TargetAmount=target; Currency="EUR"; Deadline=deadline; CreatedAt=DateTime(2026, 9, 15) }
let private entry amount (date: DateTime) : GoalEntry = { Id=1; GoalId=1; Amount=amount; Note=""; Date=date }

[<Fact>]
let ``a goal reports what is saved, the pace and when it is reached`` () =
    let entries = [ entry 100m (DateTime(2026, 9, 15)); entry 100m (DateTime(2026, 10, 15)); entry 100m (DateTime(2026, 11, 15)) ]
    let p = Planning.progress today (goal 600m (Nullable(DateTime(2027, 3, 16)))) entries
    Assert.Equal(300m, p.Saved)
    Assert.Equal(50m, p.Percentage)
    Assert.InRange(p.MonthlyPace, 99m, 102m)
    Assert.InRange(p.MonthlyNeeded.Value, 99m, 102m)
    Assert.InRange(p.ExpectedDate.Value, DateTime(2027, 3, 10), DateTime(2027, 3, 20))

[<Fact>]
let ``empty, finished, overdue and shrinking goals stay finite`` () =
    let empty = Planning.progress today (goal 600m (Nullable())) []
    Assert.Equal(0m, empty.Percentage)
    Assert.Equal(None, empty.ExpectedDate)
    Assert.Equal(None, empty.MonthlyNeeded)
    let finished = Planning.progress today (goal 600m (Nullable(DateTime(2027, 1, 1)))) [ entry 700m today ]
    Assert.Equal(Some 0m, finished.MonthlyNeeded)
    Assert.Equal(None, finished.ExpectedDate)
    let overdue = Planning.progress today (goal 600m (Nullable(DateTime(2026, 1, 1)))) [ entry 100m today ]
    Assert.Equal(Some 500m, overdue.MonthlyNeeded)
    let shrinking = Planning.progress today (goal 600m (Nullable())) [ entry 100m (DateTime(2020, 1, 1)); entry -50m today ]
    Assert.Equal(None, shrinking.ExpectedDate)

let private rule id kind pattern category : CategoryRule = { Id=id; Pattern=pattern; MatchKind=kind; Category=category }

[<Fact>]
let ``the most specific rule wins`` () =
    let rules =
        [ rule 1 "contains" "uber" "Transport"; rule 2 "starts" "Uber Eats" "Eating out"
          rule 3 "contains" "uber eats" "Other"; rule 4 "exact" "UBER" "Taxi" ]
    let category merchant = Planning.ruleFor rules merchant |> Option.map (fun r -> r.Category)
    Assert.Equal(Some "Taxi", category "Uber")
    Assert.Equal(Some "Eating out", category "UBER EATS Berlin")
    Assert.Equal(Some "Other", category "PAYPAL *UBER EATS")
    Assert.Equal(Some "Transport", category "uber trip")
    Assert.Equal(None, category "Metro")

[<Fact>]
let ``rules, goals and income reject what cannot be stored safely`` () =
    let isError = function Error _ -> true | Ok _ -> false
    Assert.True(Planning.validateRule { Pattern="a"; MatchKind="contains"; Category="x" } |> isError)
    Assert.True(Planning.validateRule { Pattern="ab"; MatchKind="regex"; Category="x" } |> isError)
    Assert.True(Planning.validateRule { Pattern=null; MatchKind=null; Category=null } |> isError)
    Assert.True(Planning.validateGoal { Name=null; TargetAmount=0m; Currency=null; Deadline=Nullable() } |> isError)
    Assert.True(Planning.validateIncome { Amount= -1m; Currency="EUR"; Source="x"; Note=null; Date=today } |> isError)
    match Planning.validateIncome { Amount=1m; Currency=" eur "; Source=" Pay "; Note=null; Date=today } with
    | Ok dto -> Assert.Equal(("EUR", "Pay", ""), (dto.Currency, dto.Source, dto.Note))
    | Error e -> failwithf "%A" e

[<Fact>]
let ``local time follows the zone, including daylight saving`` () =
    let utc = DateTime(2026, 6, 30, 22, 30, 0, DateTimeKind.Utc)
    Assert.Equal(DateTime(2026, 7, 1, 1, 30, 0), Clock.inZone "Europe/Bucharest" utc)
    Assert.Equal(DateTime(2026, 1, 15, 14, 0, 0), Clock.inZone "Europe/Bucharest" (DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc)))
    Assert.Equal(DateTime(2026, 6, 30, 22, 30, 0), Clock.inZone "" utc)
    for bad in [ null; ""; "Mars/Olympus"; "../../etc/passwd"; String('a', 500) ] do
        Assert.Equal(None, Clock.tryZone bad)
