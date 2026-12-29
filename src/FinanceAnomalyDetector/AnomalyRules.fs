namespace FinanceAnomalyDetector

open System

/// Pure detection rules. Each rule returns at most one anomaly per expense,
/// tagged with a stable RuleCode so resolved findings survive re-runs.
module AnomalyRules =

    let getSeverity score =
        if score >= 90 then "critical"
        elif score >= 70 then "high"
        elif score >= 40 then "medium"
        else "low"

    let mkAnomaly (expenseId: int) (code: string) (score: int) (reason: string) (recommendation: string) : Anomaly =
        { Id = 0
          UserId = 0
          ExpenseId = expenseId
          RuleCode = code
          Score = score
          Severity = getSeverity score
          Reason = reason
          Recommendation = recommendation
          DetectedAt = DateTime.UtcNow
          IsResolved = false
          Typical = Nullable() }

    let defaults = {
        OutlierDeviations = 3m
        MerchantMultiple = 4m
        HikePercent = 20
        DuplicateMinutes = 10
        NightStart = 1
        NightEnd = 4
        NewMerchantMultiple = 5m
        BurstCount = 4
        DisabledRules = []
    }

    let ruleCodes = [ "CAT_OUTLIER"; "MERCHANT_SPIKE"; "SUB_HIKE"; "DUPLICATE"; "BURST"; "NEW_MERCHANT"; "CAT_CHANGE"; "NIGHT" ]

    let validateSettings (s: DetectionSettings) =
        let within low high value = value >= low && value <= high
        if isNull (box s.DisabledRules) || s.DisabledRules |> List.exists (fun r -> not (List.contains r ruleCodes)) then Error "Unknown rule."
        elif not (within 2m 8m s.OutlierDeviations) then Error "Category sensitivity must be between 2 and 8."
        elif not (within 1.5m 20m s.MerchantMultiple) then Error "The merchant multiple must be between 1.5 and 20."
        elif not (within 5 200 s.HikePercent) then Error "The price increase must be between 5 and 200 percent."
        elif not (within 1 1440 s.DuplicateMinutes) then Error "The duplicate window must be between 1 minute and 24 hours."
        elif not (within 0 23 s.NightStart && within 0 23 s.NightEnd) then Error "Night hours must be between 0 and 23."
        elif not (within 2m 50m s.NewMerchantMultiple) then Error "The new merchant multiple must be between 2 and 50."
        elif not (within 3 20 s.BurstCount) then Error "The number of rapid charges must be between 3 and 20."
        else Ok { s with DisabledRules = List.distinct s.DisabledRules }

    /// sprintf ignores the precision of decimals, so averages need this.
    let private money (value: decimal) = value.ToString("0.00", Globalization.CultureInfo.InvariantCulture)

    let private comparedWith (typical: decimal) (anomaly: Anomaly) : Anomaly = { anomaly with Typical = Nullable(Math.Round(typical, 2)) }

    /// A bank export without times puts every charge at midnight.
    let private hasTime (date: DateTime) = date.TimeOfDay <> TimeSpan.Zero

    /// Running sums over a set of expense amounts. The engine builds one per
    /// category/merchant group and derives leave-one-out views in O(1),
    /// instead of re-scanning the group for every expense.
    type AmountAggregate = {
        N : int
        Sum : float
        SumSquares : float
        SumDec : decimal
    }

    module AmountAggregate =
        let empty = { N = 0; Sum = 0.0; SumSquares = 0.0; SumDec = 0m }

        let add (amount: decimal) (agg: AmountAggregate) =
            let v = float amount
            { N = agg.N + 1; Sum = agg.Sum + v; SumSquares = agg.SumSquares + v * v; SumDec = agg.SumDec + amount }

        let ofExpenses (expenses: Expense list) =
            expenses |> List.fold (fun agg e -> add e.Amount agg) empty

        /// The aggregate without one member's amount.
        let excluding (amount: decimal) (agg: AmountAggregate) =
            let v = float amount
            { N = agg.N - 1; Sum = agg.Sum - v; SumSquares = agg.SumSquares - v * v; SumDec = agg.SumDec - amount }

    /// CAT_OUTLIER core: `agg` covers the category history excluding the
    /// expense itself. z-score when n >= 5, 3x-average for 3 <= n < 5.
    let checkCategoryOutlierWith (settings: DetectionSettings) (expense: Expense) (agg: AmountAggregate) =
        let limit = float settings.OutlierDeviations
        let n = agg.N
        if n >= 5 then
            let mean = agg.Sum / float n
            let variance = max 0.0 ((agg.SumSquares - agg.Sum * agg.Sum / float n) / float (n - 1))
            let stdDev = sqrt variance
            if stdDev > 0.0 then
                let z = (float expense.Amount - mean) / stdDev
                // Very steady prices make any cent look extreme, hence the second condition.
                if z >= limit && float expense.Amount > mean * 1.3 then
                    let score = min 100 (50 + int (min z 10.0 * 10.0))
                    Some (mkAnomaly expense.Id "CAT_OUTLIER" score
                            (sprintf "Charges in '%s' are usually around %.2f; this one is %.1f times that." expense.Category mean (float expense.Amount / mean))
                            "Review this transaction and check if it was intentional."
                          |> comparedWith (decimal mean))
                else None
            elif mean > 0.0 && float expense.Amount > mean * limit then
                // Identical historical amounts: fall back to the multiple check.
                let score = 70
                Some (mkAnomaly expense.Id "CAT_OUTLIER" score
                        (sprintf "Every other charge in '%s' is %.2f." expense.Category mean)
                        "Review this transaction and check if it was intentional."
                      |> comparedWith (decimal mean))
            else None
        elif n >= 3 then
            let avg = agg.SumDec / decimal n
            if avg > 0m && expense.Amount > avg * settings.OutlierDeviations then
                let score = int (min 100m ((expense.Amount / avg) * 10m + 50m))
                Some (mkAnomaly expense.Id "CAT_OUTLIER" score
                        (sprintf "This is %.1f times the '%s' average, based on a short history." (float (expense.Amount / avg)) expense.Category)
                        "Review this transaction and check if it was intentional."
                      |> comparedWith avg)
            else None
        else None

    let checkCategoryOutlierAgg expense agg = checkCategoryOutlierWith defaults expense agg

    /// CAT_OUTLIER: statistical outlier within the expense's category.
    let checkCategoryOutlier (expense: Expense) (history: Expense list) =
        let agg =
            history
            |> List.filter (fun e -> e.Currency = expense.Currency && e.Category = expense.Category && e.Id <> expense.Id)
            |> AmountAggregate.ofExpenses
        checkCategoryOutlierAgg expense agg

    /// MERCHANT_SPIKE core: `agg` covers the merchant history excluding the
    /// expense itself.
    let checkMerchantSpikeWith (settings: DetectionSettings) (expense: Expense) (agg: AmountAggregate) =
        if agg.N < 2 then None
        else
            let avg = agg.SumDec / decimal agg.N
            if avg = 0m then None
            elif expense.Amount > avg * settings.MerchantMultiple then
                let score = int (min 100m ((expense.Amount / avg) * 10m + 40m))
                Some (mkAnomaly expense.Id "MERCHANT_SPIKE" score
                        (sprintf "You usually spend about %s at %s; this is %.1f times that." (money avg) expense.Merchant (float (expense.Amount / avg)))
                        "Verify the purchase amount."
                      |> comparedWith avg)
            else None

    let checkMerchantSpikeAgg expense agg = checkMerchantSpikeWith defaults expense agg

    /// MERCHANT_SPIKE: unusually large amount versus the merchant's history.
    let checkMerchantSpike (expense: Expense) (history: Expense list) =
        let agg =
            history
            |> List.filter (fun e -> e.Currency = expense.Currency && e.Merchant = expense.Merchant && e.Id <> expense.Id)
            |> AmountAggregate.ofExpenses
        checkMerchantSpikeAgg expense agg

    /// CAT_CHANGE: merchant appears under a category it normally isn't in.
    let checkCategoryChange (expense: Expense) (history: Expense list) =
        let merchantHistory = history |> List.filter (fun e -> e.Currency = expense.Currency && e.Merchant = expense.Merchant && e.Id <> expense.Id)
        if merchantHistory.Length < 3 then None
        else
            let categories = merchantHistory |> List.countBy (fun e -> e.Category) |> List.sortByDescending snd
            let mainCategory = fst categories.Head
            if mainCategory <> expense.Category then
                Some (mkAnomaly expense.Id "CAT_CHANGE" 65
                        (sprintf "Merchant '%s' is usually in '%s' but this is '%s'." expense.Merchant mainCategory expense.Category)
                        "Check for misclassification.")
            else None

    /// DUPLICATE: same merchant and amount within a 10-minute window.
    /// Only the later of the pair is flagged, so one incident yields one anomaly.
    let checkDuplicate (expense: Expense) (history: Expense list) =
        let isDuplicateOf (e: Expense) =
            e.Id < expense.Id
            && e.Currency = expense.Currency
            && e.Merchant = expense.Merchant
            && e.Amount = expense.Amount
            && abs (e.Date - expense.Date).TotalMinutes <= 10.0
        if history |> List.exists isDuplicateOf then
            Some (mkAnomaly expense.Id "DUPLICATE" 85
                    (sprintf "Possible duplicate charge of %.2M at %s within 10 minutes." expense.Amount expense.Merchant)
                    "Check whether you were charged twice for the same purchase.")
        else None

    let duplicateAnomaly (minutes: int) (expense: Expense) =
        let merchant, amount = expense.Merchant, money expense.Amount
        // Whole sentences, so that the interface can translate them.
        let reason =
            if not (hasTime expense.Date) then sprintf "%s charged %s twice on the same day." merchant amount
            elif minutes % 60 = 0 then sprintf "%s charged %s twice within %d h." merchant amount (minutes / 60)
            else sprintf "%s charged %s twice within %d minutes." merchant amount minutes
        mkAnomaly expense.Id "DUPLICATE" 85 reason
            "Check whether you were charged twice for the same purchase."

    let private mkSubHike (settings: DetectionSettings) (expense: Expense) (usualAmount: decimal) =
        if usualAmount > 0m && expense.Amount > usualAmount * (1m + decimal settings.HikePercent / 100m) && expense.Amount - usualAmount > 1m then
            let pct = int (min (decimal Int32.MaxValue) (((expense.Amount / usualAmount) - 1m) * 100m))
            Some (mkAnomaly expense.Id "SUB_HIKE" 60
                    (sprintf "Recurring charge at %s is %d%% above its usual %s." expense.Merchant pct (money usualAmount))
                    "Check whether this subscription's price increased."
                  |> comparedWith usualAmount)
        else None

    /// Evaluates the prior-charge aggregates for the SUB_HIKE stability
    /// criteria (mirrors Recurring.detect: 3+ charges over 3+ distinct
    /// months, coefficient of variation <= 0.2). Returns the rounded usual
    /// amount when the pattern is stable.
    let private stableRecurringAmount (n: int) (sum: float) (sumSquares: float) (monthCount: int) =
        if n < Recurring.MinOccurrences || monthCount < Recurring.MinDistinctMonths || not (Recurring.isMonthly n monthCount) then None
        else
            let mean = sum / float n
            if mean <= 0.0 then None
            else
                let stdDev = sqrt (max 0.0 (sumSquares / float n - mean * mean))
                if stdDev / mean > Recurring.MaxAmountVariation then None
                else Some (Math.Round(decimal mean, 2))

    /// SUB_HIKE batch form: walks one merchant's charges chronologically,
    /// checking each against the aggregates of the strictly earlier ones -
    /// O(n log n) per merchant instead of O(n) per expense.
    let detectSubscriptionHikes (settings: DetectionSettings) (merchantCharges: Expense list) =
        let byDate =
            merchantCharges
            |> List.sortBy (fun e -> e.Date)
            |> List.groupBy (fun e -> e.Date)
        let mutable n = 0
        let mutable sum = 0.0
        let mutable sumSquares = 0.0
        let mutable months = Set.empty
        let hikes = ResizeArray()
        for _, group in byDate do
            // Same-timestamp charges never see each other as "prior".
            match stableRecurringAmount n sum sumSquares (Set.count months) with
            | Some usual -> for e in group do mkSubHike settings e usual |> Option.iter hikes.Add
            | None -> ()
            for e in group do
                let v = float e.Amount
                n <- n + 1
                sum <- sum + v
                sumSquares <- sumSquares + v * v
                months <- Set.add (e.Date.Year, e.Date.Month) months
        List.ofSeq hikes

    /// SUB_HIKE: a stable recurring charge (subscription, rent, ...) suddenly
    /// costs 20%+ more than its historical average.
    let checkSubscriptionHike (expense: Expense) (history: Expense list) =
        let mutable n = 0
        let mutable sum = 0.0
        let mutable sumSquares = 0.0
        let mutable months = Set.empty
        for e in history do
            if e.Currency = expense.Currency && e.Merchant = expense.Merchant && e.Id <> expense.Id && e.Date < expense.Date then
                let v = float e.Amount
                n <- n + 1
                sum <- sum + v
                sumSquares <- sumSquares + v * v
                months <- Set.add (e.Date.Year, e.Date.Month) months
        stableRecurringAmount n sum sumSquares (Set.count months)
        |> Option.bind (mkSubHike defaults expense)

    /// NIGHT: transaction inside the night hours, both ends included. The
    /// range may cross midnight.
    let checkNightWith (settings: DetectionSettings) (expense: Expense) =
        let hour = expense.Date.Hour
        let inside =
            if settings.NightStart <= settings.NightEnd then hour >= settings.NightStart && hour <= settings.NightEnd
            else hour >= settings.NightStart || hour <= settings.NightEnd
        if inside && hasTime expense.Date then
            Some (mkAnomaly expense.Id "NIGHT" 50
                    (sprintf "Paid at %s, during your night hours." (expense.Date.ToString "HH:mm"))
                    "Confirm if you made this purchase.")
        else None

    let checkNightSpending expense = checkNightWith defaults expense

    /// BURST: many charges at one merchant within an hour, the way stolen cards
    /// are tested. The charge that reaches the limit is flagged, once per hour.
    let detectBursts (settings: DetectionSettings) (merchantCharges: Expense list) =
        let window = System.Collections.Generic.Queue<Expense>()
        [ for e in merchantCharges |> List.filter (fun e -> hasTime e.Date) |> List.sortBy (fun e -> e.Date, e.Id) do
            while window.Count > 0 && (e.Date - window.Peek().Date).TotalMinutes > 60.0 do window.Dequeue() |> ignore
            window.Enqueue e
            if window.Count >= settings.BurstCount then
                yield mkAnomaly e.Id "BURST" 75
                        (sprintf "%d charges at %s within one hour." window.Count e.Merchant)
                        "Rapid small charges can mean a card is being tested. Check them with your bank if they are not yours."
                window.Clear() ]

    /// NEW_MERCHANT: the only charge at a merchant is far above everyday
    /// spending. Needs enough history to know what everyday spending is.
    let detectNewMerchants (settings: DetectionSettings) (currencyCharges: Expense list) =
        if currencyCharges.Length < 20 then []
        else
            let amounts = currencyCharges |> List.map (fun e -> e.Amount) |> Array.ofList |> Array.sort
            let median = amounts[amounts.Length / 2]
            let upper = amounts[amounts.Length * 9 / 10]
            if median <= 0m then []
            else
                currencyCharges |> List.groupBy (fun e -> e.Merchant) |> List.choose (function
                    | _, [ e ] when e.Amount > median * settings.NewMerchantMultiple && e.Amount >= upper ->
                        Some (mkAnomaly e.Id "NEW_MERCHANT" (int (min 80m (45m + e.Amount / median)))
                                (sprintf "First charge at %s, and well above your typical %s." e.Merchant (money median))
                                "Make sure you recognise this merchant."
                              |> comparedWith median)
                    | _ -> None)
