namespace FinanceAnomalyDetector

open System
open Giraffe
open Microsoft.AspNetCore.Http

/// Findings, detection settings, reports over the whole history and changes
/// to many expenses at once.
module ReviewApi =
    open Http

    let currencyParam (ctx: HttpContext) =
        ctx.TryGetQueryStringValue "currency" |> Option.filter (String.IsNullOrWhiteSpace >> not)

    /// Loads the history once and settles the currency for a report.
    let private report (build: int -> string -> Expense list -> HttpHandler) : HttpHandler =
        withAnalyticsGate (fun next ctx ->
            let userId = getUserId ctx
            let expenses = Storage.getExpenseHistory userId
            build userId (Stats.resolveCurrency userId (currencyParam ctx) expenses) expenses next ctx)

    let overview : HttpHandler = withAnalyticsGate (fun next ctx -> json (Review.overview (getUserId ctx) (currencyParam ctx)) next ctx)

    let cashflow : HttpHandler = report (fun userId currency expenses ->
        json {| currency = currency; months = Review.cashflow (Clock.now userId) currency (Planning.incomes userId) expenses |})

    let yearly : HttpHandler = fun next ctx ->
        let now = Clock.now (getUserId ctx)
        let year =
            match ctx.TryGetQueryStringValue "year" with
            | None | Some "" -> Some now.Year
            | Some text -> match Int32.TryParse text with | true, y when y >= 1900 && y <= 2100 -> Some y | _ -> None
        match year with
        | None -> badRequest "year must be between 1900 and 2100" next ctx
        | Some year -> report (fun userId currency expenses -> json (Review.year now year currency (Planning.incomes userId) expenses)) next ctx

    let merchants : HttpHandler = report (fun _ currency expenses -> json (Review.merchants currency expenses))

    let merchant : HttpHandler = fun next ctx ->
        match ctx.TryGetQueryStringValue "name" with
        | Some name when name.Length > 0 && name.Length <= 200 ->
            report (fun userId currency expenses ->
                match Review.merchant (Clock.now userId) currency name expenses with
                | Some detail -> json detail
                | None -> notFound "Merchant") next ctx
        | _ -> badRequest "name is required" next ctx

    let budgetSuggestions : HttpHandler = report (fun userId currency expenses ->
        let money = expenses |> List.filter (fun e -> e.Currency = currency)
        json {| currency = currency; suggestions = Review.budgetSuggestions (Clock.now userId) currency (Storage.getBudgets userId) money |})

    let calendar : HttpHandler = withAnalyticsGate (fun next ctx ->
        let userId = getUserId ctx
        let now = Clock.now userId
        let file = Storage.getExpenseHistory userId |> Insights.activeRecurring now |> Review.calendarFile now
        (setHttpHeader "Content-Type" "text/calendar; charset=utf-8"
         >=> setHttpHeader "Content-Disposition" "attachment; filename=\"recurring-payments.ics\""
         >=> setBodyFromString file) next ctx)

    // ---- findings ----

    let anomalies : HttpHandler = fun next ctx ->
        json (Storage.getAnomalyViews (getUserId ctx) (ctx.TryGetQueryStringValue "status" = Some "dismissed")) next ctx

    let reopen id : HttpHandler = fun next ctx ->
        if Storage.reopenAnomaly (getUserId ctx) id then success next ctx else notFound "Finding" next ctx

    let resolveAll : HttpHandler = fun next ctx -> json {| resolved = Storage.resolveAll (getUserId ctx) |} next ctx

    /// Runs the engine again and answers with the number of findings.
    let private rerun : HttpHandler = fun next ctx -> task {
        match! AnomalyEngine.tryRunAll analyticsWait ctx.RequestAborted (getUserId ctx) with
        | Some detected -> return! json {| status = "success"; detected = Nullable detected |} next ctx
        | None ->
            // The change itself is saved; the findings follow in the background.
            scheduleDetection ctx
            return! json {| status = "success"; detected = Nullable<int>() |} next ctx
    }

    let mute id : HttpHandler = fun next ctx ->
        if Storage.muteFromAnomaly (getUserId ctx) id then rerun next ctx else notFound "Finding" next ctx

    let unmute id : HttpHandler = fun next ctx ->
        if Storage.deleteMute (getUserId ctx) id then rerun next ctx else notFound "Muted rule" next ctx

    // ---- detection settings ----

    let detection : HttpHandler = fun next ctx ->
        let userId = getUserId ctx
        json {| settings = AnomalyEngine.settingsOf userId; defaults = AnomalyRules.defaults; rules = AnomalyRules.ruleCodes
                mutes = Storage.getMutes userId |} next ctx

    let private withSettings (handler: DetectionSettings -> HttpHandler) : HttpHandler =
        withBody<DetectionSettings> (fun dto ->
            match AnomalyRules.validateSettings dto with
            | Error message -> badRequest message
            | Ok settings -> handler settings)

    let saveDetection : HttpHandler = withSettings (fun settings next ctx ->
        AnomalyEngine.saveSettings (getUserId ctx) settings
        rerun next ctx)

    /// What the proposed settings would find, without saving anything.
    let previewDetection : HttpHandler = withSettings (fun settings ->
        withAnalyticsGate (fun next ctx ->
            let found = Storage.getExpenseHistory (getUserId ctx) |> AnomalyEngine.detectWith settings
            json {| total = found |> List.distinctBy (fun a -> a.ExpenseId) |> List.length
                    rules = found |> List.countBy (fun a -> a.RuleCode) |> List.map (fun (code, count) -> {| ruleCode = code; count = count |}) |} next ctx))

    // ---- many expenses at once ----

    let bulk : HttpHandler = withBody<BulkRequest> (fun dto next ctx ->
        let userId = getUserId ctx
        let finish changed : HttpHandler =
            if changed > 0 then scheduleDetection ctx
            json {| changed = changed |}
        if isNull (box dto.Ids) || dto.Ids.IsEmpty || dto.Ids.Length > 500 then badRequest "Select between 1 and 500 expenses." next ctx
        else
            match dto.Action with
            | "delete" -> finish (Storage.bulkDelete userId dto.Ids) next ctx
            | "categorize" when Validation.isValidString 100 dto.Category && Validation.isSingleLine dto.Category ->
                finish (Storage.bulkCategorize userId dto.Ids (dto.Category.Trim())) next ctx
            | "categorize" -> badRequest "Category is required and max 100 characters." next ctx
            | _ -> badRequest "Unknown action." next ctx)

    let renameCategory : HttpHandler = withBody<RenameRequest> (fun dto next ctx ->
        let valid name = Validation.isValidString 100 name && Validation.isSingleLine name
        if not (valid dto.From && valid dto.To) then badRequest "Both category names are required and max 100 characters." next ctx
        else
            let changed = Storage.renameCategory (getUserId ctx) dto.From (dto.To.Trim())
            if changed > 0 then scheduleDetection ctx
            json {| changed = changed |} next ctx)

    // ---- public ----

    let playground : HttpHandler = fun next ctx ->
        json {| currency = Playground.Currency; date = Playground.probeDay; merchants = Playground.merchants |> List.map fst
                recent = Playground.history |> List.rev |> List.truncate 5 |> List.map (fun e -> {| date = e.Date; merchant = e.Merchant; amount = e.Amount |}) |} next ctx

    let playgroundCheck : HttpHandler = withBody<Playground.Probe> (fun probe ->
        match Playground.check probe with
        | Ok findings -> json {| findings = findings |}
        | Error message -> badRequest message)
