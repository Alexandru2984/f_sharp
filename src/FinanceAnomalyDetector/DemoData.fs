namespace FinanceAnomalyDetector

open System

/// Deterministic sample dataset for empty accounts and guests: eight months of
/// realistic spending up to today that exercises the detection rules, plus a
/// second currency so the currency selector has something to show.
module DemoData =

    let budgets = [
        "Groceries", 400m
        "Eating out", 180m
        "Entertainment", 60m
        "Transport", 90m
    ]

    let private dto amount currency category merchant description (date: DateTime) : ExpenseDto =
        { Amount = amount
          Currency = currency
          Category = category
          Merchant = merchant
          Description = description
          Date = date }

    let private months (now: DateTime) = [ for back in 7 .. -1 .. 0 -> DateTime(now.Year, now.Month, 1).AddMonths -back ]
    let private day (anchor: DateTime) d hour minute =
        DateTime(anchor.Year, anchor.Month, min d (DateTime.DaysInMonth(anchor.Year, anchor.Month)), hour, minute, 0)

    /// Generates the dataset relative to `now`; `seed` varies the jitter so
    /// two demo accounts don't look byte-identical.
    let generate (seed: int) (now: DateTime) =
        let rng = Random(seed)
        let around (usual: decimal) (spread: decimal) = Math.Round(usual + decimal (rng.NextDouble()) * spread * 2m - spread, 2)
        let pick (options: string list) = options[rng.Next options.Length]
        let ago days hour minute = now.Date.AddDays(-float days).AddHours(float hour).AddMinutes(float minute)

        let regular =
            months now |> List.collect (fun m ->
                let netflix = day m 5 12 0
                [ dto 1200m "USD" "Housing" "Sunrise Apartments" "Monthly rent" (day m 1 9 0)
                  // The most recent charge carries the price increase.
                  dto (if netflix.AddMonths 1 > now then 19.99m else 15.99m) "USD" "Entertainment" "Netflix" "Subscription" netflix
                  dto 9.99m "USD" "Entertainment" "Spotify" "Subscription" (day m 7 12 30)
                  dto 45m "USD" "Health" "PulseGym" "Membership" (day m 3 18 0)
                  dto (around 82m 8m) "USD" "Utilities" "PowerGrid Co" "Electricity" (day m 15 10 0)
                  for d in [ 2; 6; 9; 13; 16; 20; 23; 27 ] do
                      dto (around 41m 14m) "USD" "Groceries" (pick [ "Lidl"; "Lidl"; "Carrefour" ]) "" (day m d 17 (rng.Next 60))
                  for d in [ 4; 8; 12; 19; 22; 26 ] do
                      dto (around 24m 9m) "USD" "Eating out" (pick [ "La Piazza"; "Sushi Go"; "Burger Hub" ]) "" (day m d 19 (rng.Next 60))
                  for d in [ 3; 10; 14; 17; 24; 28 ] do
                      dto (around 9m 4m) "USD" "Transport" (pick [ "Metro Card"; "Uber" ]) "" (day m d 8 (rng.Next 60)) ])

        let travel =
            let m = (months now)[4]
            [ dto 120m "EUR" "Travel" "AirConnect" "Flight" (day m 10 6 40)
              dto 200m "EUR" "Travel" "Hotel Aurora" "2 nights" (day m 11 14 0)
              dto 25m "EUR" "Travel" "City Museum" "Tickets" (day m 12 11 0) ]

        let incidents =
            [ dto 249.99m "USD" "Shopping" "TechWorld" "Headphones" (ago 2 16 20)
              dto 249.99m "USD" "Shopping" "TechWorld" "Headphones" (ago 2 16 24)
              dto 89.5m "USD" "Eating out" "CityBar" "" (ago 4 2 37)
              dto 412m "USD" "Groceries" "Lidl" "Party stock-up" (ago 6 18 0) ]

        regular @ travel @ incidents |> List.filter (fun e -> e.Date <= now)

    let incomes (now: DateTime) : IncomeDto list =
        months now |> List.collect (fun m ->
            [ { Amount=2650m; Currency="USD"; Source="Salary"; Note=""; Date=day m 1 8 0 }
              if m.Month % 2 = 0 then { Amount=380m; Currency="USD"; Source="Freelance"; Note="Design work"; Date=day m 18 12 0 } ])
        |> List.filter (fun i -> i.Date <= now)

    let goals (now: DateTime) : (GoalDto * GoalEntryDto list) list =
        let monthly amount = months now |> List.map (fun m -> { Amount=amount; Note=""; Date=day m 2 9 0 }) |> List.filter (fun e -> e.Date <= now)
        [ { Name="Emergency fund"; TargetAmount=5000m; Currency="USD"; Deadline=Nullable() }, monthly 250m
          { Name="Two weeks in Lisbon"; TargetAmount=1400m; Currency="USD"; Deadline=Nullable(DateTime(now.Year, now.Month, 1).AddMonths 6) }, monthly 90m ]

    let private romanian =
        Map [ "Groceries", "Alimente"; "Eating out", "Restaurante"; "Entertainment", "Divertisment"; "Transport", "Transport"; "Housing", "Locuință"
              "Health", "Sănătate"; "Utilities", "Utilități"; "Travel", "Călătorii"; "Shopping", "Cumpărături"
              "Monthly rent", "Chiria lunară"; "Subscription", "Abonament"; "Membership", "Abonament"; "Electricity", "Curent electric"
              "Flight", "Zbor"; "2 nights", "2 nopți"; "Tickets", "Bilete"; "Headphones", "Căști"; "Party stock-up", "Cumpărături pentru petrecere"
              "Salary", "Salariu"; "Freelance", "Colaborări"; "Design work", "Design"
              "Emergency fund", "Fond de urgență"; "Two weeks in Lisbon", "Două săptămâni la Lisabona"; "USD", "RON"; "EUR", "EUR"; "", "" ]

    /// Fills an empty account, in Romanian or English; None when it already has expenses.
    let loadIn (inRomanian: bool) userId =
        let now = Clock.now userId
        let own text = if inRomanian then romanian[text] else text
        let expenses = generate userId now |> List.map (fun e -> { e with Category = own e.Category; Description = own e.Description; Currency = own e.Currency })
        Storage.seedDemo userId expenses (budgets |> List.map (fun (category, limit) -> own category, limit))
        |> Option.map (fun count ->
            for income in incomes now do
                Planning.addIncome userId { income with Source = own income.Source; Note = own income.Note; Currency = own income.Currency } |> ignore
            for goal, entries in goals now do
                Planning.addGoal userId { goal with Name = own goal.Name; Currency = own goal.Currency } |> Option.iter (fun id -> for entry in entries do Planning.addGoalEntry userId id entry |> ignore)
            count)

    let load userId = loadIn false userId
