namespace FinanceAnomalyDetector

open Giraffe

/// Income, goals, categorisation rules and preferences.
module PlanningApi =
    open Http

    let private validated validate (handler: 'T -> HttpHandler) : HttpHandler =
        withBody<'T> (fun dto -> match validate dto with Error errors -> validationErrors errors | Ok valid -> handler valid)

    let private found what ok : HttpHandler = if ok then success else notFound what

    // ---- income ----

    let incomes : HttpHandler = fun next ctx -> json (Planning.incomes (getUserId ctx)) next ctx

    let addIncome : HttpHandler = validated Planning.validateIncome (fun dto next ctx ->
        match Planning.addIncome (getUserId ctx) dto with
        | Some income -> json income next ctx
        | None -> conflict (sprintf "An account can hold at most %d income entries." Planning.MaxIncomes) next ctx)

    let updateIncome id : HttpHandler = validated Planning.validateIncome (fun dto next ctx ->
        found "Income" (Planning.updateIncome (getUserId ctx) id dto) next ctx)

    let deleteIncome id : HttpHandler = fun next ctx -> found "Income" (Planning.deleteIncome (getUserId ctx) id) next ctx

    // ---- goals ----

    let goals : HttpHandler = fun next ctx ->
        let userId = getUserId ctx
        json (Planning.goals userId (Clock.now userId)) next ctx

    let addGoal : HttpHandler = validated Planning.validateGoal (fun dto next ctx ->
        match Planning.addGoal (getUserId ctx) dto with
        | Some id -> json {| id = id |} next ctx
        | None -> conflict (sprintf "An account can hold at most %d goals." Planning.MaxGoals) next ctx)

    let updateGoal id : HttpHandler = validated Planning.validateGoal (fun dto next ctx ->
        found "Goal" (Planning.updateGoal (getUserId ctx) id dto) next ctx)

    let deleteGoal id : HttpHandler = fun next ctx -> found "Goal" (Planning.deleteGoal (getUserId ctx) id) next ctx

    let addGoalEntry id : HttpHandler = withBody<GoalEntryDto> (fun dto next ctx ->
        match Planning.addGoalEntry (getUserId ctx) id dto with
        | Ok () -> success next ctx
        | Error (status, message) -> failWith status message next ctx)

    let deleteGoalEntry (goalId, id) : HttpHandler = fun next ctx ->
        found "Entry" (Planning.deleteGoalEntry (getUserId ctx) goalId id) next ctx

    // ---- categorisation rules ----

    let rules : HttpHandler = fun next ctx -> json (Planning.rules (getUserId ctx)) next ctx

    let addRule : HttpHandler = validated Planning.validateRule (fun dto next ctx ->
        match Planning.addRule (getUserId ctx) dto with
        | Some rule -> json {| rule = rule; matching = Planning.applyRule (getUserId ctx) rule.Id false |} next ctx
        | None -> conflict (sprintf "An account can hold at most %d rules." Planning.MaxRules) next ctx)

    let applyRule id : HttpHandler = fun next ctx ->
        match Planning.applyRule (getUserId ctx) id true with
        | Some changed ->
            if changed > 0 then scheduleDetection ctx
            json {| changed = changed |} next ctx
        | None -> notFound "Rule" next ctx

    let deleteRule id : HttpHandler = fun next ctx -> found "Rule" (Planning.deleteRule (getUserId ctx) id) next ctx

    // ---- preferences ----

    let savePreferences : HttpHandler = withBody<PreferencesDto> (fun dto next ctx ->
        let zone = if isNull dto.TimeZone then "" else dto.TimeZone.Trim()
        let currency = if isNull dto.Currency then "" else dto.Currency.Trim().ToUpperInvariant()
        if zone <> "" && (Clock.tryZone zone).IsNone then badRequest "Unknown time zone." next ctx
        elif currency <> "" && not (Validation.isCurrency currency) then badRequest "Currency must be a three-letter code (e.g. RON, EUR, USD)." next ctx
        else
            let userId = getUserId ctx
            Storage.savePreferences userId { Storage.getPreferences userId with TimeZone = zone; Currency = currency }
            json {| timeZone = zone; currency = currency |} next ctx)
