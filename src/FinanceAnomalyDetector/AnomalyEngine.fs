namespace FinanceAnomalyDetector

open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks

module AnomalyEngine =
    open AnomalyRules

    /// One pass builds per-category/per-merchant aggregates; each expense is
    /// then scored against O(1) leave-one-out views of its own groups, and
    /// SUB_HIKE runs as a chronological walk per merchant. Keeps a full run
    /// near-linear instead of O(n^2).
    let detectWith (settings: DetectionSettings) (expenses: Expense list) =
        let byCategory = expenses |> List.groupBy (fun e -> e.Currency, e.Category) |> Map.ofList
        let byMerchant = expenses |> List.groupBy (fun e -> e.Currency, e.Merchant) |> Map.ofList
        let categoryAggs = byCategory |> Map.map (fun _ group -> AmountAggregate.ofExpenses group)
        let merchantAggs = byMerchant |> Map.map (fun _ group -> AmountAggregate.ofExpenses group)
        let categoryCounts = byMerchant |> Map.map (fun _ group -> group |> List.countBy (fun e -> e.Category) |> List.sortBy (fun (c,n) -> -n,c) |> List.truncate 2)
        // Prior IDs in a date-ordered set give logarithmic duplicate lookup.
        let duplicateIds =
            byMerchant |> Map.toList |> List.collect (fun (_, group) ->
                group |> List.groupBy (fun e -> e.Amount) |> List.collect (fun (_, charges) ->
                    let dates = System.Collections.Generic.SortedSet<System.DateTime>()
                    charges |> List.sortBy (fun e -> e.Id) |> List.choose (fun e ->
                        let lower = e.Date.AddMinutes(-float settings.DuplicateMinutes)
                        let upper = e.Date.AddMinutes(float settings.DuplicateMinutes)
                        let duplicate = not (Seq.isEmpty (dates.GetViewBetween(lower, upper)))
                        dates.Add(e.Date) |> ignore
                        if duplicate then Some e.Id else None))) |> Set.ofList
        let perExpense =
            expenses |> List.collect (fun e ->
                let merchantKey = e.Currency, e.Merchant
                let counts = categoryCounts.[merchantKey]
                let categoryChange =
                    let others = counts |> List.map (fun (c,n) -> c, n - (if c = e.Category then 1 else 0))
                    if merchantAggs.[merchantKey].N - 1 < 3 then None
                    else
                        let main = others |> List.sortBy (fun (c,n) -> -n,c) |> List.head |> fst
                        if main = e.Category then None
                        else Some (mkAnomaly e.Id "CAT_CHANGE" 65 (sprintf "Merchant '%s' is usually in '%s' but this is '%s'." e.Merchant main e.Category) "Check for misclassification.")
                let duplicate =
                    if Set.contains e.Id duplicateIds then Some (duplicateAnomaly settings.DuplicateMinutes e) else None
                [ checkCategoryOutlierWith settings e (AmountAggregate.excluding e.Amount categoryAggs.[e.Currency, e.Category])
                  checkMerchantSpikeWith settings e (AmountAggregate.excluding e.Amount merchantAggs.[merchantKey])
                  categoryChange; duplicate; checkNightWith settings e ] |> List.choose id)
        let perMerchant =
            byMerchant |> Map.toList |> List.collect (fun (_, group) -> detectSubscriptionHikes settings group @ detectBursts settings group)
        let newMerchants = expenses |> List.groupBy (fun e -> e.Currency) |> List.collect (snd >> detectNewMerchants settings)
        perExpense @ perMerchant @ newMerchants
        |> List.filter (fun a -> not (List.contains a.RuleCode settings.DisabledRules))

    let detectAll expenses = detectWith defaults expenses

    /// The account's own thresholds; anything unreadable falls back to the defaults.
    let settingsOf userId =
        match (Storage.getPreferences userId).DetectionJson with
        | "" -> defaults
        | json ->
            try
                match System.Text.Json.JsonSerializer.Deserialize<DetectionSettings>(json) |> validateSettings with
                | Ok settings -> settings
                | Error _ -> defaults
            with :? System.Text.Json.JsonException -> defaults

    let saveSettings userId (settings: DetectionSettings) =
        Storage.savePreferences userId { Storage.getPreferences userId with DetectionJson = System.Text.Json.JsonSerializer.Serialize settings }

    /// Re-evaluates every rule for the user's full history. Findings the user
    /// already resolved stay resolved: a fresh anomaly matching a resolved
    /// (ExpenseId, RuleCode) pair - or a pre-RuleCode 'LEGACY' resolution for
    /// the same expense - is suppressed instead of resurrected.
    let private runUnlocked userId =
        let expenses = Storage.getExpenseHistory userId
        let resolvedKeys = Storage.getResolvedAnomalyKeys userId |> Set.ofList
        let isSuppressed (a: Anomaly) =
            Set.contains (a.ExpenseId, a.RuleCode) resolvedKeys
            || Set.contains (a.ExpenseId, "LEGACY") resolvedKeys
        let mutes = Storage.getMutes userId |> List.map (fun m -> m.RuleCode, m.Merchant) |> Set.ofList
        let isMuted =
            if mutes.IsEmpty then fun _ -> false
            else
                let merchants = expenses |> List.map (fun e -> e.Id, e.Merchant) |> dict
                fun (a: Anomaly) -> Set.contains (a.RuleCode, merchants[a.ExpenseId]) mutes
        let fresh =
            detectWith (settingsOf userId) expenses
            |> List.filter (fun a -> not (isSuppressed a) && not (isMuted a))
        Storage.replaceUnresolvedAnomalies userId fresh
        fresh.Length

    /// The number of open findings, or None when the service is too busy.
    let tryRunAll (wait: System.TimeSpan) ct userId =
        HistoryGate.tryRun userId wait ct (fun () -> Task.FromResult(runUnlocked userId))

    // ---- background execution ----

    /// Per-user coalescing state. A burst of data changes collapses into at
    /// most one in-flight run plus one queued rerun, so rapid mutations never
    /// spawn a blocked thread per request (no threadpool starvation) and never
    /// pile up redundant recomputations.
    type private RunState() =
        let gate = obj ()
        let mutable running = false
        let mutable rerun = false
        /// True if the caller should start the run loop; otherwise the request
        /// is folded into the already-running loop.
        member _.TryAcquire() =
            lock gate (fun () ->
                if running then rerun <- true; false
                else running <- true; true)
        /// Called at the end of a run: true if another run was requested meanwhile.
        member _.ShouldContinue() =
            lock gate (fun () ->
                if rerun then rerun <- false; true
                else running <- false; false)

    let private runStates = ConcurrentDictionary<int, RunState>()

    /// Fire-and-forget detection run, serialized and coalesced per user.
    /// Failures are logged, not thrown.
    let triggerBackgroundRun (log: exn -> unit) userId =
        let state = runStates.GetOrAdd(userId, fun _ -> RunState())
        if state.TryAcquire() then
            Task.Run<unit>(fun () -> task {
                let mutable again = true
                while again do
                    try
                        let! finished = tryRunAll (System.TimeSpan.FromMinutes 5.0) CancellationToken.None userId
                        if finished.IsNone then log (System.TimeoutException "Detection waited too long for a place")
                    with ex -> log ex
                    again <- state.ShouldContinue()
            })
            |> ignore
