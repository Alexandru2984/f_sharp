namespace FinanceAnomalyDetector

open System
open System.Globalization
open System.Text

/// Views that look at the whole history: the overview, one year, one merchant,
/// money in against money out. Every amount belongs to a single currency.
module Review =
    let private month (date: DateTime) = date.ToString("yyyy-MM", CultureInfo.InvariantCulture)
    let private day (date: DateTime) = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    let private total (expenses: Expense list) = expenses |> List.sumBy (fun e -> e.Amount)

    // ---- budgets ----

    type BudgetPace = {
        Category : string
        Currency : string
        Limit : decimal
        Spent : decimal
        Percentage : decimal
        Projected : decimal
        /// The day this month's limit is used up at the current pace.
        ExhaustedOn : DateTime option
    }

    let budgetPaces (now: DateTime) currency (budgets: Budget list) (money: Expense list) =
        let active = Insights.activeRecurring now money
        let byCategory = money |> List.groupBy (fun e -> e.Category) |> Map.ofList
        budgets |> List.filter (fun b -> b.Currency = currency) |> List.map (fun b ->
            let own = Map.tryFind b.Category byCategory |> Option.defaultValue []
            let merchants = own |> List.map (fun e -> e.Merchant) |> Set.ofList
            let f = Insights.forecast now (active |> List.filter (fun r -> r.Category = b.Category && merchants.Contains r.Merchant)) own
            let until (date: DateTime) = f.Spent + f.Pace * decimal (date - now.Date).Days + (f.Due |> List.filter (fun (d, _) -> d <= date) |> List.sumBy snd)
            let exhausted =
                if f.Spent >= b.LimitAmount then None
                else
                    [ now.Day + 1 .. DateTime.DaysInMonth(now.Year, now.Month) ]
                    |> List.map (fun d -> DateTime(now.Year, now.Month, d))
                    |> List.tryFind (fun date -> until date > b.LimitAmount)
            { Category=b.Category; Currency=b.Currency; Limit=b.LimitAmount; Spent=f.Spent
              Percentage=(if b.LimitAmount = 0m then 0m else Math.Round(f.Spent / b.LimitAmount * 100m, 1))
              Projected=Insights.monthEndTotal now f; ExhaustedOn=exhausted })
        |> List.sortByDescending (fun b -> b.Percentage)

    /// Typical monthly spending for categories without a limit, from the last
    /// three complete months.
    let budgetSuggestions (now: DateTime) currency (budgets: Budget list) (money: Expense list) =
        let first = DateTime(now.Year, now.Month, 1)
        let have = budgets |> List.filter (fun b -> b.Currency = currency) |> List.map (fun b -> b.Category) |> Set.ofList
        let months = [ for back in 1 .. 3 -> month (first.AddMonths -back) ]
        money |> List.filter (fun e -> e.Date < first && e.Date >= first.AddMonths -3 && not (have.Contains e.Category))
        |> List.groupBy (fun e -> e.Category)
        |> List.choose (fun (category, items) ->
            let totals = months |> List.map (fun m -> items |> List.filter (fun e -> month e.Date = m) |> total) |> List.sort
            let median = totals[1]
            if median <= 0m then None
            else
                let step = if median < 100m then 5m elif median < 1000m then 10m else 50m
                Some {| category=category; limit=Math.Ceiling(median / step) * step; typical=Math.Round(median, 2) |})
        |> List.sortByDescending (fun s -> s.typical) |> List.truncate 8

    // ---- cash flow ----

    let cashflow (now: DateTime) currency (incomes: Income list) (expenses: Expense list) =
        let sums (items: (DateTime * decimal) list) = items |> List.groupBy (fst >> month) |> List.map (fun (m, l) -> m, List.sumBy snd l) |> Map.ofList
        let received = incomes |> List.filter (fun i -> i.Currency = currency) |> List.map (fun i -> i.Date, i.Amount) |> sums
        let spent = expenses |> List.filter (fun e -> e.Currency = currency) |> List.map (fun e -> e.Date, e.Amount) |> sums
        let first = DateTime(now.Year, now.Month, 1)
        [ for back in 11 .. -1 .. 0 ->
            let m = month (first.AddMonths -back)
            let value map = Map.tryFind m map |> Option.defaultValue 0m
            {| month=m; income=value received; spent=value spent; net=value received - value spent |} ]

    // ---- overview ----

    let overview userId currencyOpt =
        let now = Clock.now userId
        let expenses = Storage.getExpenseHistory userId
        let incomes = Planning.incomes userId
        let planning = CSharpIntegration.viewOf userId currencyOpt expenses
        let currency = planning.Summary.Currency
        let money = expenses |> List.filter (fun e -> e.Currency = currency)
        let insights = Insights.compute now currency expenses
        let floor = insights.SpentToDate + planning.Summary.RemainingThisMonth
        let first = DateTime(now.Year, now.Month, 1)
        let previousMonth = first.AddMonths -1
        let previousDays =
            let byDay = money |> List.filter (fun e -> e.Date >= previousMonth && e.Date < first) |> List.groupBy (fun e -> e.Date.Day) |> List.map (fun (d, l) -> d, total l) |> Map.ofList
            [ 1 .. DateTime.DaysInMonth(previousMonth.Year, previousMonth.Month) ]
            |> List.mapFold (fun running d -> let sum = running + (Map.tryFind d byDay |> Option.defaultValue 0m) in sum, sum) 0m |> fst
        let horizon = now.Date.AddDays 14.0
        let upcoming =
            (insights.Upcoming |> List.filter (fun r -> r.NextExpectedDate.Date >= now.Date && r.NextExpectedDate.Date <= horizon)
             |> List.map (fun r -> {| name=r.Merchant; amount=r.AverageAmount; date=r.NextExpectedDate.Date; planned=false |}))
            @ (planning.Summary.Upcoming |> List.filter (fun p -> p.DueDate <= horizon && p.MatchedExpenseId.IsNone)
               |> List.map (fun p -> {| name=p.Name; amount=p.Cost; date=p.DueDate; planned=true |}))
            |> List.sortBy (fun u -> u.date, u.name)
        let alerts = Storage.getAnomalyViews userId false
        let monthIncome = incomes |> List.filter (fun i -> i.Currency = currency && i.Date >= first && i.Date < first.AddMonths 1) |> List.sumBy (fun i -> i.Amount)
        let recentQuery : ExpenseQuery =
            { Page=1; PageSize=8; Category=None; Search=None; From=None; To=Some (now.Date.AddDays 1.0); Currency=None; MinAmount=None; MaxAmount=None; Sort="newest" }
        {| currency=currency; month=month now; previousMonth=month previousMonth; today=day now; daysInMonth=insights.DaysInMonth; dayOfMonth=now.Day
           expenseCount=expenses.Length; spent=insights.SpentToDate; previousSamePeriod=insights.PreviousSamePeriod
           changePercent=insights.ChangePercent; previousMonthTotal=(List.last previousDays); projected=max insights.ProjectedTotal floor
           daily=insights.Daily; previousCumulative=previousDays; income=monthIncome
           budgets=budgetPaces now currency (Storage.getBudgets userId) money
           alerts=List.truncate 5 alerts; alertCount=(Storage.getOpenAnomalyExpenseIds userId).Length
           upcoming=List.truncate 8 upcoming
           goals=(Planning.goals userId now |> List.map (fun g -> {| id=g.Id; name=g.Name; currency=g.Currency; targetAmount=g.TargetAmount; saved=g.Saved; percentage=g.Percentage |}))
           recent=(Storage.queryExpenses userId recentQuery).Items
           planningState=planning.Connection.State; planningAlerts=planning.Summary.Alerts.Length |}

    // ---- one year ----

    let year (now: DateTime) (year: int) currency (incomes: Income list) (all: Expense list) =
        let money = all |> List.filter (fun e -> e.Currency = currency)
        let items = money |> List.filter (fun e -> e.Date.Year = year)
        let previous = money |> List.filter (fun e -> e.Date.Year = year - 1)
        let days = items |> List.groupBy (fun e -> e.Date.Date) |> List.sortBy fst
        let spentOn = days |> List.map fst |> Set.ofList
        // Days before the first record ever are unknown, not free of spending.
        let start = money |> List.fold (fun d e -> min d e.Date.Date) (DateTime(year, 12, 31)) |> max (DateTime(year, 1, 1))
        let finish = min now.Date (DateTime(year, 12, 31))
        let quiet = if items.IsEmpty then [] else [ for i in 0 .. (finish - start).Days do let d = start.AddDays(float i) in if not (spentOn.Contains d) then d ]
        let longest, longestEnd, _ =
            quiet |> List.fold (fun (best, bestEnd, (run, last: DateTime)) d ->
                let run = if last.AddDays 1.0 = d then run + 1 else 1
                (if run > best then run, Some d, (run, d) else best, bestEnd, (run, d))) (0, None, (0, DateTime.MinValue))
        let sum = total items
        let before = previous |> List.groupBy (fun e -> e.Category) |> List.map (fun (c, l) -> c, total l) |> Map.ofList
        {| year=year; currency=currency
           years=(money |> List.map (fun e -> e.Date.Year) |> List.append [ now.Year ] |> List.distinct |> List.sortDescending)
           total=sum; previousTotal=total previous; count=items.Length
           income=(incomes |> List.filter (fun i -> i.Currency = currency && i.Date.Year = year) |> List.sumBy (fun i -> i.Amount))
           days=(days |> List.map (fun (d, l) -> {| date=day d; total=total l; count=l.Length |}))
           months=[ for m in 1 .. 12 ->
                      {| month=sprintf "%04d-%02d" year m
                         total=items |> List.filter (fun e -> e.Date.Month = m) |> total
                         previous=previous |> List.filter (fun e -> e.Date.Month = m) |> total |} ]
           categories=(items |> List.groupBy (fun e -> e.Category)
                       |> List.map (fun (c, l) ->
                            let t = total l
                            {| category=c; total=t; previous=(Map.tryFind c before |> Option.defaultValue 0m); share=Math.Round(t / sum * 100m, 1) |})
                       |> List.sortByDescending (fun c -> c.total) |> List.truncate 20)
           merchants=(items |> List.groupBy (fun e -> e.Merchant) |> List.map (fun (m, l) -> {| merchant=m; total=total l; count=l.Length |})
                      |> List.sortByDescending (fun m -> m.total) |> List.truncate 10)
           mostVisited=(items |> List.countBy (fun e -> e.Merchant) |> List.sortByDescending snd |> List.tryHead |> Option.map (fun (m, n) -> {| merchant=m; count=n |}))
           largest=(items |> List.sortByDescending (fun e -> e.Amount) |> List.tryHead)
           busiestWeekday=(items |> List.groupBy (fun e -> e.Date.DayOfWeek) |> List.sortByDescending (snd >> total) |> List.tryHead |> Option.map (fst >> string))
           noSpendDays=quiet.Length; longestNoSpendStreak=longest; longestNoSpendEnd=(longestEnd |> Option.map day)
           firstDay=day start; lastDay=day finish |}

    // ---- merchants ----

    let merchants currency (all: Expense list) =
        all |> List.filter (fun e -> e.Currency = currency) |> List.groupBy (fun e -> e.Merchant)
        |> List.map (fun (name, items) ->
            {| merchant=name; count=items.Length; total=total items; average=Math.Round(total items / decimal items.Length, 2)
               lastDate=(items |> List.map (fun e -> e.Date) |> List.max)
               category=(items |> List.countBy (fun e -> e.Category) |> List.sortBy (fun (c, n) -> -n, c) |> List.head |> fst) |})
        |> List.sortByDescending (fun m -> m.count, m.total) |> List.truncate 500

    let merchant (now: DateTime) currency (name: string) (all: Expense list) =
        match all |> List.filter (fun e -> e.Currency = currency && e.Merchant = name) |> List.sortBy (fun e -> e.Date, e.Id) with
        | [] -> None
        | items ->
            let amounts = items |> List.map (fun e -> e.Amount) |> List.sort
            let first = DateTime(now.Year, now.Month, 1)
            Some {| merchant=name; currency=currency; count=items.Length; total=total items
                    average=Math.Round(total items / decimal items.Length, 2); median=amounts[amounts.Length / 2]
                    smallest=List.head amounts; largest=List.last amounts
                    firstDate=items.Head.Date; lastDate=(List.last items).Date
                    categories=(items |> List.countBy (fun e -> e.Category) |> List.sortByDescending snd |> List.map (fun (c, n) -> {| category=c; count=n |}))
                    months=[ for back in 11 .. -1 .. 0 -> let m = month (first.AddMonths -back) in {| month=m; total=items |> List.filter (fun e -> month e.Date = m) |> total |} ]
                    recent=(items |> List.rev |> List.truncate 10) |}

    // ---- calendar file ----

    /// Expected recurring payments as an iCalendar file with all-day events.
    let calendarFile (now: DateTime) (payments: Recurring.RecurringTransaction list) =
        let output = StringBuilder()
        let line (text: string) =
            // RFC 5545: at most 75 octets per line, continuations start with a space.
            let mutable octets = 0
            for rune in text.EnumerateRunes() do
                if octets + rune.Utf8SequenceLength > 73 then
                    output.Append("\r\n ") |> ignore
                    octets <- 1
                output.Append(rune.ToString()) |> ignore
                octets <- octets + rune.Utf8SequenceLength
            output.Append("\r\n") |> ignore
        let escape (text: string) = text.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\n", " ").Replace("\r", " ")
        line "BEGIN:VCALENDAR"
        line "VERSION:2.0"
        line "PRODID:-//Finance Anomaly Detector//Recurring payments//EN"
        for p in payments do
            for ahead in 0 .. 2 do
                let date = p.NextExpectedDate.Date.AddMonths ahead
                if date >= now.Date then
                    let id = sprintf "%s|%s|%s" p.Merchant p.Currency (day date) |> Accounts.digest
                    line "BEGIN:VEVENT"
                    line (sprintf "UID:%s@finance" (id.Substring(0, 32).ToLowerInvariant()))
                    line ("DTSTAMP:" + now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture))
                    line ("DTSTART;VALUE=DATE:" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture))
                    line ("SUMMARY:" + escape (sprintf "%s, about %s %s" p.Merchant (p.AverageAmount.ToString("0.00", CultureInfo.InvariantCulture)) p.Currency))
                    line "DESCRIPTION:Estimated from your recorded charges."
                    line "TRANSP:TRANSPARENT"
                    line "END:VEVENT"
        line "END:VCALENDAR"
        output.ToString()
