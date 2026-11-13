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
        let active = Recurring.detect money |> List.filter (fun r -> r.LastDate >= now.Date.AddMonths(-2) && r.LastDate < tomorrow)
        let recurringMonthly = active |> List.sumBy (fun r -> r.AverageAmount)
        { Month = first.ToString("yyyy-MM"); Currency = currency
          DaysElapsed = now.Day; DaysInMonth = days; DaysRemaining = days - now.Day
          SpentToDate = spent; DailyAverage = Math.Round(spent / decimal now.Day, 2)
          ProjectedTotal = Math.Round(spent / decimal now.Day * decimal days, 2)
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
        let expenses = Storage.getAllExpenses userId
        let currency = currencyOpt |> Option.defaultValue (Stats.dominantCurrency expenses)
        compute DateTime.UtcNow currency expenses
