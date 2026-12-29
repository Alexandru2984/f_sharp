namespace FinanceAnomalyDetector

open System

/// Transparent spending estimates; all amounts belong to one currency.
module Insights =
    type DaySpending = { Day : int; Amount : decimal; Cumulative : decimal }
    type WeekdaySpending = { Day : string; Total : decimal; Count : int }
    type SpendingInsights = {
        Month : string
        Currency : string
        DaysElapsed : int
        DaysInMonth : int
        DaysRemaining : int
        SpentToDate : decimal
        DailyAverage : decimal
        ProjectedTotal : decimal
        BaselineProjectedTotal : decimal
        PlannedRemainingThisMonth : decimal
        PlannedMonthlyEquivalent : decimal
        ExpectedMinimumMonthTotal : decimal
        PlanningAlertCount : int
        PlanningState : string
        PreviousSamePeriod : decimal
        ChangePercent : decimal option
        NoSpendingDays : int
        LargestExpense : Expense option
        Daily : DaySpending list
        ByWeekday : WeekdaySpending list
        RecurringMonthly : decimal
        RecurringAnnual : decimal
        Upcoming : Recurring.RecurringTransaction list
    }

    type Forecast = {
        Spent : decimal
        /// Everyday spending per remaining day, without recurring charges.
        Pace : decimal
        /// Recurring charges still expected this month.
        Due : (DateTime * decimal) list
    }

    /// Rent on the 1st says nothing about the 2nd, so recurring charges are
    /// counted once, on their day. The pace of the first days of a month leans
    /// on the last three months, when there is enough history.
    let forecast (now: DateTime) (active: Recurring.RecurringTransaction list) (money: Expense list) =
        let first = DateTime(now.Year, now.Month, 1)
        let monthEnd = first.AddMonths 1
        let recurring = active |> List.map (fun r -> r.Merchant) |> Set.ofList
        let sumOf from until onlyVariable =
            money |> List.sumBy (fun e ->
                if e.Date >= from && e.Date < until && not (onlyVariable && recurring.Contains e.Merchant) then e.Amount else 0m)
        let tomorrow = now.Date.AddDays 1.0
        let variable = sumOf first tomorrow true
        let start = money |> List.fold (fun earliest e -> min earliest e.Date.Date) first |> max (first.AddMonths -3)
        let historyDays = decimal (first - start).TotalDays
        let pace =
            if historyDays < 45m then variable / decimal now.Day
            else (variable + 7m * sumOf start first true / historyDays) / (decimal now.Day + 7m)
        { Spent = sumOf first tomorrow false
          Pace = pace
          Due = active |> List.filter (fun r -> r.NextExpectedDate >= tomorrow && r.NextExpectedDate < monthEnd) |> List.map (fun r -> r.NextExpectedDate.Date, r.AverageAmount) }

    let monthEndTotal (now: DateTime) (f: Forecast) =
        Math.Round(f.Spent + f.Pace * decimal (DateTime.DaysInMonth(now.Year, now.Month) - now.Day) + (f.Due |> List.sumBy snd), 2)

    let activeRecurring (now: DateTime) (money: Expense list) =
        Recurring.detect money |> List.filter (fun r -> r.LastDate >= now.Date.AddMonths(-2) && r.LastDate < now.Date.AddDays 1.0)

    let compute (now: DateTime) (currency: string) (expenses: Expense list) =
        let money = expenses |> List.filter (fun (e: Expense) -> e.Currency = currency)
        let first = DateTime(now.Year, now.Month, 1)
        let tomorrow = now.Date.AddDays(1.0)
        // Use calendar days including today, excluding future-dated transactions.
        let current = money |> List.filter (fun (e: Expense) -> e.Date >= first && e.Date < tomorrow)
        let spent = current |> List.sumBy (fun (e: Expense) -> e.Amount)
        let days = DateTime.DaysInMonth(now.Year, now.Month)
        let previousStart = first.AddMonths(-1)
        let previousEnd = previousStart.AddDays(float (min now.Day (DateTime.DaysInMonth(previousStart.Year, previousStart.Month))))
        let previous = money |> List.filter (fun (e: Expense) -> e.Date >= previousStart && e.Date < previousEnd) |> List.sumBy (fun (e: Expense) -> e.Amount)
        let dailyAmounts = current |> List.groupBy (fun (e: Expense) -> e.Date.Day) |> List.map (fun (day,items) -> day, List.sumBy (fun (e: Expense) -> e.Amount) items) |> Map.ofList
        let daily =
            [1..now.Day] |> List.mapFold (fun running day ->
                let amount = Map.tryFind day dailyAmounts |> Option.defaultValue 0m
                { Day = day; Amount = amount; Cumulative = running + amount }, running + amount) 0m |> fst
        let active = activeRecurring now money
        let recurringMonthly = active |> List.sumBy (fun r -> r.AverageAmount)
        { Month = first.ToString("yyyy-MM"); Currency = currency
          DaysElapsed = now.Day; DaysInMonth = days; DaysRemaining = days - now.Day
          SpentToDate = spent; DailyAverage = Math.Round(spent / decimal now.Day, 2)
          ProjectedTotal = monthEndTotal now (forecast now active money)
          BaselineProjectedTotal = Math.Round(spent / decimal now.Day * decimal days, 2)
          PlannedRemainingThisMonth = 0m; PlannedMonthlyEquivalent = 0m
          ExpectedMinimumMonthTotal = spent; PlanningAlertCount = 0; PlanningState = "disconnected"
          PreviousSamePeriod = previous
          ChangePercent = if previous = 0m then None else Some (Math.Round((spent - previous) / previous * 100m, 1))
          NoSpendingDays = now.Day - dailyAmounts.Count
          LargestExpense = current |> List.sortByDescending (fun (e: Expense) -> e.Amount) |> List.tryHead
          Daily = daily
          ByWeekday =
              [ DayOfWeek.Monday; DayOfWeek.Tuesday; DayOfWeek.Wednesday; DayOfWeek.Thursday; DayOfWeek.Friday; DayOfWeek.Saturday; DayOfWeek.Sunday ]
              |> List.map (fun day ->
                  let items = current |> List.filter (fun (e: Expense) -> e.Date.DayOfWeek = day)
                  { Day = string day; Total = List.sumBy (fun (e: Expense) -> e.Amount) items; Count = items.Length })
          RecurringMonthly = recurringMonthly; RecurringAnnual = recurringMonthly * 12m
          Upcoming = active |> List.sortBy (fun r -> r.NextExpectedDate) }

    let get userId currencyOpt =
        let expenses = Storage.getExpenseHistory userId
        let planning = CSharpIntegration.viewOf userId currencyOpt expenses
        let currency = planning.Summary.Currency
        let result = compute (Clock.now userId) currency expenses
        let floor = result.SpentToDate + planning.Summary.RemainingThisMonth
        // The history has no descriptions; read the one row that is shown in full.
        { result with LargestExpense=(result.LargestExpense |> Option.bind (fun e -> Storage.getExpenseById userId e.Id))
                      PlannedRemainingThisMonth=planning.Summary.RemainingThisMonth
                      PlannedMonthlyEquivalent=planning.Summary.MonthlyEquivalent
                      ExpectedMinimumMonthTotal=floor
                      ProjectedTotal=max result.ProjectedTotal floor
                      PlanningAlertCount=planning.Summary.Alerts.Length
                      PlanningState=planning.Connection.State }
