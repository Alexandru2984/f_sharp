namespace FinanceAnomalyDetector

open System

/// The public try-it-out on the landing page: one visitor-chosen transaction,
/// checked by the real engine against a fixed, invented statement.
module Playground =
    [<Literal>]
    let Currency = "EUR"

    /// The day after the invented statement ends.
    let probeDay = DateTime(2026, 11, 29)

    let private charge amount merchant category (date: DateTime) : ExpenseDto =
        { Amount=amount; Currency=Currency; Category=category; Merchant=merchant; Description=""; Date=date }

    let history : ExpenseDto list =
        let at (d: DateTime) hour minute = d.Date.AddHours(float hour).AddMinutes(float minute)
        [ for week in 1 .. 24 do
            let d = probeDay.AddDays(float (-7 * week - 1))
            charge (38m + decimal (week * 7 % 23) + 0.40m) "Corner Market" "Groceries" (at d 18 (week * 11 % 60))
            charge (2.40m * decimal (1 + week % 3)) "City Transit" "Transport" (at (d.AddDays 2.0) 8 11)
            if week % 2 = 0 then charge (19m + decimal (week * 5 % 16)) "Luna Bistro" "Eating out" (at (d.AddDays 3.0) 19 40)
          // This month's charge is the one the visitor changes.
          for back in 1 .. 5 do
            charge 11.99m "Streamly" "Subscriptions" (at (DateTime(2026, 11, 27).AddMonths -back) 9 0)
          charge 47.20m "Corner Market" "Groceries" (at (DateTime(2026, 11, 24)) 17 42)
          charge 2.40m "City Transit" "Transport" (at (DateTime(2026, 11, 25)) 8 11)
          charge 28.50m "Luna Bistro" "Eating out" (at (DateTime(2026, 11, 26)) 19 55)
          charge 52.80m "Corner Market" "Groceries" (at (DateTime(2026, 11, 28)) 18 3) ]
        |> List.sortBy (fun e -> e.Date)

    /// The merchants a visitor can choose from, with their usual category.
    let merchants = [ "Corner Market", "Groceries"; "Streamly", "Subscriptions"; "Luna Bistro", "Eating out"; "Nordlicht Audio", "Shopping" ]

    type Probe = { Merchant : string; Amount : decimal; Hour : int; Twice : bool }

    let check (probe: Probe) =
        match merchants |> List.tryFind (fun (m, _) -> m = probe.Merchant) with
        | None -> Error "Choose one of the listed merchants."
        | Some _ when probe.Amount < 1m || probe.Amount > 5000m -> Error "Choose an amount between 1 and 5,000."
        | Some _ when probe.Hour < 0 || probe.Hour > 23 -> Error "Choose an hour between 0 and 23."
        | Some (merchant, category) ->
            let time = probeDay.AddHours(float probe.Hour).AddMinutes 40.0
            let probeCharge = charge probe.Amount merchant category time
            let all = history @ (if probe.Twice then [ { probeCharge with Date=time.AddMinutes -3.0 } ] else []) @ [ probeCharge ]
            let expenses : Expense list =
                all |> List.mapi (fun i e ->
                    { Id=i + 1; UserId=0; Amount=e.Amount; Currency=e.Currency; Category=e.Category; Merchant=e.Merchant
                      Description=""; Date=e.Date; CreatedAt=e.Date })
            AnomalyEngine.detectAll expenses
            |> List.filter (fun a -> a.ExpenseId = expenses.Length)
            |> List.sortByDescending (fun a -> a.Score)
            |> List.map (fun a -> {| ruleCode=a.RuleCode; score=a.Score; severity=a.Severity; reason=a.Reason; typical=a.Typical |})
            |> Ok
