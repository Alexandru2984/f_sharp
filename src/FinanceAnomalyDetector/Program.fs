namespace FinanceAnomalyDetector

open System
open System.IO
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.DependencyInjection
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Hosting
open Giraffe
open Microsoft.Extensions.Logging
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.Authentication.Cookies
open Microsoft.AspNetCore.DataProtection
open System.Security.Claims

module Program =
    open Http

    let errorHandler (ex: Exception) (logger: ILogger) =
        logger.LogError(ex, "An unhandled exception has occurred while executing the request.")
        clearResponse >=> setHttpHeader "Cache-Control" "no-store" >=> setStatusCode 500 >=> json {| error = "Internal server error" |}

    let authChallenge : HttpHandler =
        setStatusCode 401 >=> json {| error = "Unauthorized" |}

    let getHealth : HttpHandler =
        fun next ctx -> json {| status = "OK" |} next ctx
        
    let private tryParseDate (value: string) =
        match DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None) with
        | true, d -> Some d
        | _ -> None

    let private currencyParam = ReviewApi.currencyParam

    let private expenseQuery (ctx: HttpContext) =
        try
            let text name maxLength =
                ctx.TryGetQueryStringValue name |> Option.filter (String.IsNullOrWhiteSpace >> not)
                |> Option.map (fun v -> if v.Length > maxLength then invalidArg name "Filter is too long" else v.Trim())
            let number name fallback maxValue =
                match text name 12 with
                | None -> fallback
                | Some value ->
                    match Int32.TryParse value with
                    | true, n when n >= 1 && n <= maxValue -> n
                    | _ -> invalidArg name "Invalid pagination value"
            let date name =
                text name 10 |> Option.map (fun value ->
                    match DateTime.TryParseExact(value, "yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.None) with
                    | true, d when d.Year >= 1900 && d.Year <= 2100 -> d
                    | _ -> invalidArg name "Dates must use yyyy-MM-dd between 1900 and 2100")
            let amount name =
                text name 24 |> Option.map (fun value ->
                    match Decimal.TryParse(value, Globalization.NumberStyles.AllowDecimalPoint, Globalization.CultureInfo.InvariantCulture) with
                    | true, n when n >= 0m && n <= 100000000m -> n
                    | _ -> invalidArg name "Invalid amount filter")
            let currency = text "currency" 3 |> Option.map (fun c -> c.ToUpperInvariant())
            if currency |> Option.exists (fun c -> not (Validation.isCurrency c)) then
                invalidArg "currency" "Currency must have three letters"
            let sort = text "sort" 20 |> Option.defaultValue "newest"
            if not (Set.contains sort (set ["newest"; "oldest"; "amount-desc"; "amount-asc"])) then invalidArg "sort" "Invalid sort order"
            let query = {
                Page = number "page" 1 Int32.MaxValue; PageSize = number "pageSize" 50 200
                Category = text "category" 100; Search = text "search" 200
                From = date "from"; To = date "to" |> Option.map (fun d -> d.AddDays 1.0)
                Currency = currency; MinAmount = amount "minAmount"; MaxAmount = amount "maxAmount"; Sort = sort
            }
            if query.From.IsSome && query.To.IsSome && query.From.Value >= query.To.Value then invalidArg "to" "End date must not precede start date"
            if query.MinAmount.IsSome && query.MaxAmount.IsSome && query.MinAmount.Value > query.MaxAmount.Value then invalidArg "maxAmount" "Maximum must not be below minimum"
            Ok query
        with :? ArgumentException as ex -> Error ex.Message

    let getExpensesHandler : HttpHandler =
        fun next ctx ->
            match expenseQuery ctx with
            | Ok query -> json (Storage.queryExpenses (getUserId ctx) query) next ctx
            | Error message -> badRequest message next ctx

    let getExpenseHandler (id: int) : HttpHandler =
        fun next ctx ->
            match Storage.getExpenseById (getUserId ctx) id with
            | Some expense -> json expense next ctx
            | None -> notFound "Expense" next ctx

    let putExpenseHandler (id: int) : HttpHandler =
        fun next ctx ->
            task {
                match! tryBindJson<ExpenseDto> ctx with
                | Error msg -> return! badRequest msg next ctx
                | Ok dto ->
                    match Validation.validateExpense dto with
                    | Error errors ->
                        return! (setStatusCode 400 >=> json {| errors = errors |}) next ctx
                    | Ok validDto ->
                        if Storage.updateExpense (getUserId ctx) id validDto then
                            match Storage.getExpenseById (getUserId ctx) id with
                            | Some exp ->
                                scheduleDetection ctx
                                return! json exp next ctx
                            | None -> return! (setStatusCode 404 >=> json {| error = "Expense not found" |}) next ctx
                        else
                            return! (setStatusCode 404 >=> json {| error = "Expense not found" |}) next ctx
            }

    let deleteExpenseHandler (id: int) : HttpHandler =
        fun next ctx ->
            if Storage.deleteExpense (getUserId ctx) id then
                scheduleDetection ctx
                json {| status = "success" |} next ctx
            else
                (setStatusCode 404 >=> json {| error = "Expense not found" |}) next ctx

    /// Escapes a CSV field per RFC 4180, and neutralizes spreadsheet formula
    /// injection: a leading =, +, -, @, tab or CR would be executed as a
    /// formula when the export is opened in Excel/Sheets, so such fields are
    /// prefixed with a single quote.
    let private csvField (value: string) =
        let value = if isNull value then "" else value
        let guarded =
            if value.Length > 0 && ("=+-@\t\r\n".IndexOf(value[0]) >= 0 || (value.TrimStart().Length > 0 && "=+-@".IndexOf(value.TrimStart()[0]) >= 0)) then "'" + value
            else value
        if guarded.Contains(",") || guarded.Contains("\"") || guarded.Contains("\n") || guarded.Contains("\r") then
            "\"" + guarded.Replace("\"", "\"\"") + "\""
        else guarded

    let exportCsvHandler : HttpHandler =
        fun next ctx -> task {
            match expenseQuery ctx with
            | Error message -> return! badRequest message next ctx
            | Ok query ->
                ctx.SetHttpHeader("Content-Disposition", "attachment; filename=\"expenses.csv\"")
                ctx.SetContentType "text/csv; charset=utf-8"
                use writer = new StreamWriter(ctx.Response.Body, System.Text.UTF8Encoding(false), 65536, true)
                do! writer.WriteLineAsync("Date,Amount,Currency,Category,Merchant,Description")
                for e in Storage.streamFilteredExpenses (getUserId ctx) query do
                    ctx.RequestAborted.ThrowIfCancellationRequested()
                    do! writer.WriteLineAsync(
                        String.Join(",", e.Date.ToString("yyyy-MM-ddTHH:mm:ss"),
                            e.Amount.ToString(Globalization.CultureInfo.InvariantCulture),
                            csvField e.Currency, csvField e.Category, csvField e.Merchant, csvField e.Description))
                do! writer.FlushAsync()
                return Some ctx
        }

    let getRecurringHandler : HttpHandler =
        fun next ctx ->
            let currency = currencyParam ctx
            let expenses = Storage.getExpenseHistory (getUserId ctx) |> List.filter (fun e -> currency |> Option.forall ((=) e.Currency))
            json (Recurring.detect expenses) next ctx

    let getInsightsHandler : HttpHandler =
        fun next ctx -> json (Insights.get (getUserId ctx) (currencyParam ctx)) next ctx

    let getMonthlyReportHandler : HttpHandler =
        fun next ctx ->
            let month =
                match ctx.TryGetQueryStringValue "month" with
                | Some m when not (String.IsNullOrWhiteSpace m) -> m
                | _ -> (Clock.now (getUserId ctx)).ToString("yyyy-MM")
            if System.Text.RegularExpressions.Regex.IsMatch(month, @"\A[0-9]{4}-(0[1-9]|1[0-2])\z") then
                json (Stats.getMonthlyReport (getUserId ctx) month (currencyParam ctx)) next ctx
            else
                badRequest "month must have the format yyyy-MM" next ctx

    let deleteBudgetHandler (category: string) : HttpHandler =
        fun next ctx ->
            let currency = currencyParam ctx |> Option.defaultValue "USD"
            if Storage.deleteBudget (getUserId ctx) category currency then
                json {| status = "success" |} next ctx
            else
                (setStatusCode 404 >=> json {| error = "Budget not found" |}) next ctx

    let loadDemoDataHandler : HttpHandler =
        fun next ctx -> task {
            let userId = getUserId ctx
            match DemoData.loadIn (Http.prefersRomanian ctx) userId with
            | None -> return! (setStatusCode 409 >=> json {| error = "Demo data can only be loaded into an empty account" |}) next ctx
            | Some inserted ->
                match! AnomalyEngine.tryRunAll analyticsWait ctx.RequestAborted userId with
                | None -> scheduleDetection ctx
                | Some _ -> ()
                return! json {| expenses = inserted; budgets = List.length DemoData.budgets; anomalies = Storage.getOpenAnomalyExpenseIds userId |> List.length |} next ctx
        }

    let getCSharpHandler : HttpHandler =
        fun next ctx -> json (CSharpIntegration.view (getUserId ctx) (currencyParam ctx)) next ctx

    let private synchronizeCSharp token : HttpHandler =
        fun next ctx -> task {
            let provider = ctx.RequestServices.GetRequiredService<IDataProtectionProvider>()
            match! CSharpIntegration.synchronize provider ctx.RequestAborted (getUserId ctx) token with
            | Ok () -> return! getCSharpHandler next ctx
            | Error failure ->
                return! (setStatusCode failure.Status >=> json {| error=failure.Message; code=failure.Code |}) next ctx
        }

    let connectCSharpHandler : HttpHandler =
        fun next ctx -> task {
            match! tryBindJson<ConnectCSharpRequest> ctx with
            | Error message -> return! badRequest message next ctx
            | Ok request -> return! synchronizeCSharp (Some request.Token) next ctx
        }

    let disconnectCSharpHandler : HttpHandler =
        fun next ctx -> task {
            do! CSharpIntegration.disconnect (getUserId ctx)
            return! json {| status="success" |} next ctx
        }

    let dismissCSharpPriceHandler (sourceId: string) : HttpHandler =
        fun next ctx ->
            if Storage.dismissIntegrationPriceAlert (getUserId ctx) sourceId then json {| status="success" |} next ctx
            else (setStatusCode 404 >=> json {| error="Alert not found" |}) next ctx

    let postExpenseHandler : HttpHandler =
        fun next ctx ->
            task {
                match! tryBindJson<ExpenseDto> ctx with
                | Error msg -> return! badRequest msg next ctx
                | Ok dto ->
                    match Validation.validateExpense dto with
                    | Ok validDto ->
                        match Storage.insertExpense (getUserId ctx) validDto with
                        | Ok exp ->
                            scheduleDetection ctx
                            return! json exp next ctx
                        | Error message -> return! conflict message next ctx
                    | Error errors ->
                        return! (setStatusCode 400 >=> json {| errors = errors |}) next ctx
            }
            
    [<Literal>]
    let MaxCsvUploadBytes = 5L * 1024L * 1024L

    let importCsvHandler : HttpHandler =
        fun next ctx ->
            task {
                if not ctx.Request.HasFormContentType then
                    return! badRequest "Form content required" next ctx
                else
                    let! form = ctx.Request.ReadFormAsync()
                    let file = form.Files.GetFile("file")
                    if isNull file then
                        return! badRequest "No file uploaded" next ctx
                    elif file.Length > MaxCsvUploadBytes then
                        return! badRequest "File exceeds the 5 MB upload limit" next ctx
                    else
                        use stream = file.OpenReadStream()
                        use reader = new StreamReader(stream)
                        try
                            let parsed = CsvImport.parseCsv reader
                            match Storage.insertExpenses (getUserId ctx) parsed.Valid with
                            | Error message -> return! conflict message next ctx
                            | Ok imported ->
                                if imported > 0 then scheduleDetection ctx
                                let result = { ImportedRows = imported; SkippedRows = parsed.Skipped; ValidationErrors = parsed.Errors }
                                return! json result next ctx
                        with :? CsvHelper.CsvHelperException ->
                            return! badRequest "Could not parse the CSV file; check the header row and delimiters" next ctx
            }

    // Bound simultaneous CSV parsing/commits independently of per-user throttling.
    let private importGate = new System.Threading.SemaphoreSlim(2,2)

    /// Receives the whole upload before a place is taken: a client that sends
    /// its file slowly must not hold up everybody else's import.
    let readUpload : HttpHandler =
        fun next ctx -> task {
            if ctx.Request.HasFormContentType then
                try
                    let! _ = ctx.Request.ReadFormAsync ctx.RequestAborted
                    return! next ctx
                with
                | :? InvalidDataException -> return! badRequest "Malformed or oversized multipart upload." next ctx
                | :? BadHttpRequestException as ex -> return! failWith ex.StatusCode "The upload exceeds request limits or is malformed." next ctx
            else return! next ctx
        }

    let withImportGate (handler: HttpHandler) : HttpHandler =
        fun next ctx -> task {
            let! acquired = importGate.WaitAsync(analyticsWait, ctx.RequestAborted)
            if not acquired then
                return! (setStatusCode 429 >=> json {|error="Import processing is busy. Please retry shortly."|}) next ctx
            else
                try return! handler next ctx
                finally importGate.Release() |> ignore
        }

    let bankCsvHandler preview : HttpHandler = withImportGate (fun next ctx -> task {
        if not ctx.Request.HasFormContentType then return! badRequest "Upload one UTF-8 CSV file as multipart form data." next ctx
        else
            try
                let! form = ctx.Request.ReadFormAsync(ctx.RequestAborted)
                let file = form.Files.GetFile("file")
                if isNull file || form.Files.Count<>1 || file.Length=0L then return! badRequest "Select one nonempty CSV file." next ctx
                elif file.Length>MaxCsvUploadBytes then return! badRequest "File exceeds the 5 MB upload limit." next ctx
                else
                    use stream = file.OpenReadStream()
                    use reader = new StreamReader(stream, System.Text.UTF8Encoding(false,true), false)
                    if not preview then
                        let delimiter = if form.ContainsKey("delimiter") then form["delimiter"].ToString() else "auto"
                        let found = BankCsv.inspect delimiter reader
                        let remembered =
                            Planning.importProfile (getUserId ctx) (Planning.importSignature found.Headers)
                            |> Option.map System.Text.Json.JsonSerializer.Deserialize<CsvOptions>
                        return! json {| headers=found.Headers; sample=found.Sample; totalRows=found.TotalRows; delimiter=found.Delimiter; remembered=remembered |} next ctx
                    else
                        let raw = form["options"].ToString()
                        if raw.Length>8192 then return! badRequest "CSV options are too large." next ctx
                        else
                            let options = System.Text.Json.JsonSerializer.Deserialize<CsvOptions>(raw, System.Text.Json.JsonSerializerOptions(PropertyNameCaseInsensitive=true))
                            let parsed = BankCsv.parse options reader
                            match ImportWorkflow.createPreview (getUserId ctx) file.FileName parsed with
                            | Ok result ->
                                // The same bank uses the same columns next month.
                                Planning.rememberImport (getUserId ctx) (Planning.importSignature parsed.Headers) (System.Text.Json.JsonSerializer.Serialize options)
                                return! json result next ctx
                            | Error (code,message) -> return! (setStatusCode code >=> json {|error=message|}) next ctx
            with
            | :? System.Text.DecoderFallbackException -> return! badRequest "The file must use UTF-8 encoding." next ctx
            | :? System.Text.Json.JsonException -> return! badRequest "Column mapping and import options must be valid JSON." next ctx
            | :? CsvHelper.CsvHelperException -> return! badRequest "The CSV could not be read. Check quoting, delimiters and the 2,048-character field limit." next ctx
            | :? ArgumentException as ex -> return! badRequest ex.Message next ctx
    })

    let importPreviewHandler id : HttpHandler =
        withImportGate <| fun next ctx ->
            match ImportWorkflow.getPreview (getUserId ctx) id with
            | Ok result -> json result next ctx
            | Error (code,message) -> (setStatusCode code >=> json {|error=message|}) next ctx

    let commitImportHandler id : HttpHandler = withImportGate (fun next ctx -> task {
        match! tryBindJson<CsvCommitRequest> ctx with
        | Error message -> return! badRequest message next ctx
        | Ok dto ->
            match ImportWorkflow.commit (getUserId ctx) id dto.SkipDuplicates with
            | Ok result ->
                scheduleDetection ctx
                return! json result next ctx
            | Error (code,message) -> return! (setStatusCode code >=> json {|error=message|}) next ctx
    })

    let undoImportHandler id : HttpHandler = withImportGate (fun next ctx -> task {
        match ImportWorkflow.undo (getUserId ctx) id with
        | Ok result ->
            scheduleDetection ctx
            return! json result next ctx
        | Error (code,message) -> return! (setStatusCode code >=> json {|error=message|}) next ctx
    })

    let discardImportHandler id : HttpHandler =
        fun next ctx ->
            if ImportWorkflow.discard (getUserId ctx) id then json {|status="discarded"|} next ctx
            else (setStatusCode 404 >=> json {|error="Pending import not found."|}) next ctx
        
    let runAnomaliesHandler : HttpHandler =
        fun next ctx -> task {
            match! AnomalyEngine.tryRunAll analyticsWait ctx.RequestAborted (getUserId ctx) with
            | None -> return! analyticsBusy next ctx
            | Some count -> return! json {| detected = count; message = sprintf "Anomaly detection completed. Found %d anomalies." count |} next ctx
        }
            
    let patchAnomalyHandler (id: int) : HttpHandler =
        fun next ctx ->
            if Storage.resolveAnomaly (getUserId ctx) id then
                json {| status = "success" |} next ctx
            else
                (setStatusCode 404 >=> json {| error = "Anomaly not found" |}) next ctx
            
    let getStatsHandler : HttpHandler =
        fun next ctx -> json (Stats.getDashboardStats (getUserId ctx) (currencyParam ctx)) next ctx

    let getCategoriesHandler : HttpHandler =
        fun next ctx -> json (Stats.getCategoryBreakdown (getUserId ctx) (currencyParam ctx)) next ctx

    let getTrendsHandler : HttpHandler =
        fun next ctx -> json (Stats.getMonthlyTrends (getUserId ctx) (currencyParam ctx)) next ctx

    let getBudgetsHandler : HttpHandler =
        fun next ctx -> json (Stats.getBudgetStatus (getUserId ctx) (currencyParam ctx)) next ctx

    let getCurrenciesHandler : HttpHandler =
        fun next ctx ->
            let actual = Stats.getCurrencies (getUserId ctx)
            let known = actual |> List.map(fun c -> c.Currency) |> Set.ofList
            let planned = Storage.getPlannedSubscriptions (getUserId ctx) |> List.map(fun s -> s.Currency) |> List.distinct |> List.filter(fun c -> not (Set.contains c known))
            let extra = planned |> List.map(fun c -> ({ Currency=c; Count=0; Total=0m } : Stats.CurrencySummary))
            json (actual@extra) next ctx

    let postBudgetHandler : HttpHandler =
        fun next ctx ->
            task {
                match! tryBindJson<Budget> ctx with
                | Error msg -> return! badRequest msg next ctx
                | Ok dto ->
                    if not (Validation.isValidString 100 dto.Category && Validation.isSingleLine dto.Category) then
                        return! badRequest "Category is required and max 100 chars." next ctx
                    elif not (Validation.isValidAmount dto.LimitAmount) then
                        return! badRequest "Limit must be between 0 and 100,000,000." next ctx
                    elif not (Validation.isCurrency dto.Currency) then
                        return! badRequest "A three-letter currency is required." next ctx
                    else
                        if Storage.setBudget (getUserId ctx) (dto.Category.Trim()) (dto.Currency.ToUpperInvariant()) dto.LimitAmount then
                            return! json {| status = "success" |} next ctx
                        else
                            return! conflict (sprintf "An account can hold at most %d budgets." Storage.MaxBudgetsPerUser) next ctx
            }

    let apiRoutes =
        requiresAuthentication authChallenge >=> choose [
            GET >=> choose [
                route "/api/imports" >=> fun next ctx -> json (ImportWorkflow.history (getUserId ctx)) next ctx
                routef "/api/imports/%s" importPreviewHandler
                route "/api/expenses" >=> getExpensesHandler
                route "/api/expenses/export" >=> exportCsvHandler
                routef "/api/expenses/%i" getExpenseHandler
                route "/api/anomalies" >=> ReviewApi.anomalies
                route "/api/detection" >=> ReviewApi.detection
                route "/api/overview" >=> ReviewApi.overview
                route "/api/cashflow" >=> ReviewApi.cashflow
                route "/api/merchants" >=> ReviewApi.merchants
                route "/api/merchants/detail" >=> ReviewApi.merchant
                route "/api/recurring/calendar.ics" >=> ReviewApi.calendar
                route "/api/budgets/suggestions" >=> ReviewApi.budgetSuggestions
                route "/api/reports/yearly" >=> ReviewApi.yearly
                route "/api/incomes" >=> PlanningApi.incomes
                route "/api/goals" >=> PlanningApi.goals
                route "/api/rules" >=> PlanningApi.rules
                route "/api/recurring" >=> withAnalyticsGate getRecurringHandler
                route "/api/insights" >=> withAnalyticsGate getInsightsHandler
                route "/api/integrations/csharp" >=> withAnalyticsGate getCSharpHandler
                route "/api/stats" >=> withAnalyticsGate getStatsHandler
                route "/api/categories" >=> withAnalyticsGate getCategoriesHandler
                route "/api/currencies" >=> withAnalyticsGate getCurrenciesHandler
                route "/api/trends" >=> withAnalyticsGate getTrendsHandler
                route "/api/budgets" >=> withAnalyticsGate getBudgetsHandler
                route "/api/reports/monthly" >=> withAnalyticsGate getMonthlyReportHandler
                route "/api/me" >=> AccountApi.meHandler
                route "/api/account/sessions" >=> AccountApi.sessionsHandler
                route "/api/account/passkeys" >=> PasskeyApi.passkeys
                route "/api/account/export" >=> AccountApi.exportHandler
            ]
            POST >=> choose [
                route "/api/imports/inspect" >=> readUpload >=> bankCsvHandler false
                route "/api/imports/preview" >=> readUpload >=> bankCsvHandler true
                routef "/api/imports/%s/commit" commitImportHandler
                routef "/api/imports/%s/undo" undoImportHandler
                route "/api/expenses" >=> postExpenseHandler
                route "/api/expenses/import-csv" >=> readUpload >=> withImportGate importCsvHandler
                route "/api/expenses/bulk" >=> ReviewApi.bulk
                route "/api/categories/rename" >=> ReviewApi.renameCategory
                route "/api/anomalies/run" >=> runAnomaliesHandler
                route "/api/anomalies/resolve-all" >=> ReviewApi.resolveAll
                routef "/api/anomalies/%i/mute" ReviewApi.mute
                route "/api/detection/preview" >=> ReviewApi.previewDetection
                route "/api/incomes" >=> PlanningApi.addIncome
                route "/api/goals" >=> PlanningApi.addGoal
                routef "/api/goals/%i/entries" PlanningApi.addGoalEntry
                route "/api/rules" >=> PlanningApi.addRule
                routef "/api/rules/%i/apply" PlanningApi.applyRule
                route "/api/budgets" >=> postBudgetHandler
                route "/api/demo-data" >=> loadDemoDataHandler
                route "/api/account/change-password" >=> AccountApi.changePasswordHandler
                route "/api/account/revoke-sessions" >=> AccountApi.revokeSessionsHandler
                route "/api/account/second-step/start" >=> AccountApi.startTotpHandler
                route "/api/account/second-step/enable" >=> AccountApi.enableTotpHandler
                route "/api/account/second-step/disable" >=> AccountApi.disableTotpHandler
                route "/api/account/recovery-codes" >=> AccountApi.recoveryCodesHandler
                route "/api/account/passkeys" >=> PasskeyApi.add
                route "/api/account/passkeys/start" >=> PasskeyApi.startAdding
                route "/api/account/passkeys/confirm" >=> PasskeyApi.startConfirming
                route "/api/account/claim" >=> AccountApi.claimHandler
                route "/api/account/clear" >=> AccountApi.clearRecordsHandler
                route "/api/account/delete" >=> AccountApi.deleteAccountHandler
                route "/api/integrations/csharp/connect" >=> connectCSharpHandler
                route "/api/integrations/csharp/sync" >=> synchronizeCSharp None
            ]
            PUT >=> choose [
                routef "/api/expenses/%i" putExpenseHandler
                routef "/api/incomes/%i" PlanningApi.updateIncome
                routef "/api/goals/%i" PlanningApi.updateGoal
                route "/api/detection" >=> ReviewApi.saveDetection
                route "/api/preferences" >=> PlanningApi.savePreferences
            ]
            DELETE >=> choose [
                routef "/api/imports/%s" discardImportHandler
                route "/api/integrations/csharp" >=> disconnectCSharpHandler
                routef "/api/integrations/csharp/alerts/%s" dismissCSharpPriceHandler
                routef "/api/expenses/%i" deleteExpenseHandler
                routef "/api/account/sessions/%s" AccountApi.endSessionHandler
                routef "/api/account/passkeys/%i" PasskeyApi.remove
                routef "/api/budgets/%s" deleteBudgetHandler
                routef "/api/incomes/%i" PlanningApi.deleteIncome
                routef "/api/goals/%i/entries/%i" PlanningApi.deleteGoalEntry
                routef "/api/goals/%i" PlanningApi.deleteGoal
                routef "/api/rules/%i" PlanningApi.deleteRule
                routef "/api/detection/mutes/%i" ReviewApi.unmute
            ]
            PATCH >=> choose [
                routef "/api/anomalies/%i/resolve" patchAnomalyHandler
                routef "/api/anomalies/%i/reopen" ReviewApi.reopen
            ]
        ]

    type PublicFiles = { Directory : string }

    let webApp =
        choose [
            GET >=> route "/health" >=> getHealth
            POST >=> route "/api/login" >=> AccountApi.loginHandler
            POST >=> route "/api/register" >=> AccountApi.registerHandler
            POST >=> route "/api/logout" >=> AccountApi.logoutHandler
            POST >=> route "/api/passkey/start" >=> PasskeyApi.startSignIn
            POST >=> route "/api/passkey/login" >=> PasskeyApi.signIn
            POST >=> route "/api/recover" >=> AccountApi.recoverHandler
            POST >=> route "/api/guest" >=> AccountApi.guestHandler
            GET >=> route "/api/playground" >=> ReviewApi.playground
            POST >=> route "/api/playground" >=> ReviewApi.playgroundCheck
            routeStartsWith "/api/" >=> choose [ apiRoutes; notFound "Endpoint" ]
            GET >=> setStatusCode 404 >=> (fun next ctx ->
                let publicDir = ctx.RequestServices.GetRequiredService<PublicFiles>().Directory
                htmlFile (Path.Combine(publicDir, "404.html")) next ctx)
            notFound "Page"
        ]

    /// Everything is served from this host and nothing inline runs. Markup can
    /// only be created through the one escaping policy in core.js.
    let private contentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; font-src 'self'; img-src 'self' data:; connect-src 'self'; manifest-src 'self'; "
        + "object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'; require-trusted-types-for 'script'; trusted-types finance"

    let private pages =
        Map [ "/", "/index.html"; "/app", "/app.html"; "/docs", "/docs.html"; "/how-it-works", "/how-it-works.html"; "/privacy", "/privacy.html"
              "/ro", "/ro/index.html"; "/ro/cum-verificam", "/ro/how-it-works.html"; "/ro/confidentialitate", "/ro/privacy.html"
              "/.well-known/security.txt", "/security.txt" ]

    /// Reads an environment variable with a fallback default.
    let envOr (name: string) (fallback: string) =
        let value = Environment.GetEnvironmentVariable(name)
        if String.IsNullOrWhiteSpace(value) then fallback else value

    [<EntryPoint>]
    let main args =
        let builder = WebApplication.CreateBuilder(args)

        // Loads the nearest .env walking up from the working directory (repo
        // root in dev, publish dir in prod via systemd EnvironmentFile anyway).
        // NoClobber: real environment variables always win over .env entries.
        DotNetEnv.Env.TraversePath().NoClobber().Load() |> ignore

        let port =
            match Int32.TryParse(envOr "APP_PORT" "5000") with
            | true, p -> p
            | _ -> 5000

        let publicDir =
            let configured = envOr "PUBLIC_DIR" (Path.Combine(Directory.GetCurrentDirectory(), "public"))
            if Directory.Exists(configured) then Path.GetFullPath(configured)
            else Path.Combine(AppContext.BaseDirectory, "public")

        let dbPath = envOr "DB_PATH" (Path.Combine("data", "finance.db"))
        Storage.configure dbPath
        match Int32.TryParse(envOr "MAX_EXPENSES_PER_USER" (string Storage.maxExpensesPerUser)) with
        | true, limit when limit > 0 -> Storage.maxExpensesPerUser <- limit
        | _ -> invalidArg "MAX_EXPENSES_PER_USER" "Expected a positive number"
        match Int64.TryParse(envOr "MAX_DATABASE_MB" "4096") with
        | true, limit when limit > 0L && limit <= 1048576L -> Storage.maxDatabaseBytes <- limit * 1024L * 1024L
        | _ -> invalidArg "MAX_DATABASE_MB" "Expected a number of megabytes between 1 and 1048576"

        // Hosts permitted as the Origin/Referer of state-changing requests
        // (CSRF defense). Empty -> only the request's own Host is accepted.
        let allowedHosts = Security.parseAllowedOrigins (envOr "ALLOWED_ORIGINS" "")

        // DataProtection keys sign the auth cookie. Persist them to a private
        // directory (under the locked-down data dir) and scope them to this
        // app. Production also uses a dedicated OS user: file modes alone do
        // not isolate services sharing an OS identity.
        let keysDir =
            let dbDir = Path.GetDirectoryName(Path.GetFullPath dbPath)
            let d = envOr "KEYS_DIR" (Path.Combine(dbDir, "keys"))
            Directory.CreateDirectory(d) |> ignore
            try File.SetUnixFileMode(d, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
            with _ -> ()
            d

        builder.WebHost.ConfigureKestrel(fun serverOptions ->
            // Cap request bodies to align with the 5 MB CSV import limit.
            serverOptions.Limits.MaxRequestBodySize <- Nullable(6L * 1024L * 1024L)
            // ASPNETCORE_URLS (e.g. in containers) takes precedence; otherwise
            // bind to localhost only, since nginx fronts the app.
            if String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) then
                serverOptions.ListenLocalhost(port)
        ) |> ignore

        builder.Services.AddGiraffe() |> ignore
        builder.Services.AddSingleton<PublicFiles>({ Directory = publicDir }) |> ignore

        builder.Services.AddDataProtection()
            .SetApplicationName("FinanceAnomalyDetector")
            .PersistKeysToFileSystem(DirectoryInfo(keysDir)) |> ignore

        // Rate limiting: strict per-IP window on auth endpoints (brute force),
        // a tight per-user window on expensive endpoints, and a generous
        // per-user window on the rest of the API (authenticated DoS). Keyed on
        // the real client IP (CF-Connecting-IP behind Cloudflare).
        builder.Services.AddRateLimiter(fun options ->
            options.RejectionStatusCode <- StatusCodes.Status429TooManyRequests
            options.GlobalLimiter <-
                System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(fun ctx ->
                    let path = ctx.Request.Path.Value.ToLowerInvariant()
                    let ip = Security.clientNetwork ctx
                    let principalId =
                        let claim = ctx.User.FindFirst(ClaimTypes.NameIdentifier)
                        if isNull claim then "ip:" + ip else "user:" + claim.Value
                    let limited (window: TimeSpan) key limit =
                        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                            key,
                            fun _ ->
                                System.Threading.RateLimiting.FixedWindowRateLimiterOptions(
                                    PermitLimit = limit,
                                    Window = window,
                                    QueueLimit = 0))
                    let fixedWindow = limited (TimeSpan.FromMinutes 1.0)
                    if path = "/api/register" || path = "/api/guest" then
                        limited (TimeSpan.FromHours 1.0) (path + ":" + ip) 10
                    elif path = "/api/login" || path = "/api/recover" then
                        fixedWindow ("auth:" + ip) 10
                    elif path.StartsWith("/api/passkey/") then
                        fixedWindow ("passkey:" + ip) 20
                    elif (not (HttpMethods.IsGet ctx.Request.Method) && (path.StartsWith("/api/imports") || path.StartsWith("/api/integrations/csharp") || path.StartsWith("/api/account/"))) || path = "/api/account/export" || path = "/api/anomalies/run" || path = "/api/demo-data" || path = "/api/expenses/import-csv" then
                        fixedWindow ("heavy:" + principalId) 15
                    elif path.StartsWith("/api/") then
                        fixedWindow ("api:" + principalId) 240
                    else
                        System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("static"))
        ) |> ignore

        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
               .AddCookie(fun options ->
                   options.Events.OnRedirectToLogin <- fun context ->
                       context.Response.StatusCode <- 401
                       System.Threading.Tasks.Task.CompletedTask
                   // __Host- prefix pins the cookie to this host over HTTPS with
                   // Path=/ and no Domain, blocking sibling-subdomain injection.
                   options.Events.OnValidatePrincipal <- fun context -> task {
                       let valid = AccountApi.principalIsValid context.Principal
                       if not valid then
                           context.RejectPrincipal()
                           do! context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                   }
                   options.Cookie.Name <- "__Host-FinanceAuth"
                   options.Cookie.HttpOnly <- true
                   options.Cookie.SecurePolicy <- CookieSecurePolicy.Always
                   options.Cookie.SameSite <- Microsoft.AspNetCore.Http.SameSiteMode.Strict
                   options.ExpireTimeSpan <- TimeSpan.FromHours(8.0)
                   options.SlidingExpiration <- true
               ) |> ignore
        builder.Services.AddAuthorization() |> ignore
        builder.Services.AddHostedService<ImportPreviewCleanup>() |> ignore
        
        let app = builder.Build()
        
        Storage.initDb()
        Storage.seedAdmin()

        // Behind nginx: trust loopback proxy for the real client IP and scheme,
        // so rate limiting and Secure cookies behave correctly.
        let forwardedOptions = ForwardedHeadersOptions()
        forwardedOptions.ForwardedHeaders <-
            Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            ||| Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
        app.UseForwardedHeaders(forwardedOptions) |> ignore

        app.UseGiraffeErrorHandler(errorHandler) |> ignore
        // Headers precede auth/rate limiting/CSRF so error responses are protected too.
        app.Use(fun (ctx: HttpContext) (next: RequestDelegate) -> (task {
            let headers = ctx.Response.Headers
            headers.ContentSecurityPolicy <- contentSecurityPolicy
            headers["X-Content-Type-Options"] <- "nosniff"
            headers["Referrer-Policy"] <- "strict-origin-when-cross-origin"
            headers["X-Frame-Options"] <- "DENY"
            headers["Permissions-Policy"] <- "geolocation=(), microphone=(), camera=(), payment=(), usb=()"
            headers["Cross-Origin-Opener-Policy"] <- "same-origin"
            headers["Cross-Origin-Resource-Policy"] <- "same-origin"
            if ctx.Request.Path.StartsWithSegments(PathString "/api") then
                headers.CacheControl <- "no-store"
                headers.Pragma <- "no-cache"
                headers["X-Robots-Tag"] <- "noindex, nofollow"
                if not (List.contains ctx.Request.Path.Value ["/api/expenses/import-csv"; "/api/imports/inspect"; "/api/imports/preview"]) then
                    let limit = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()
                    if not (isNull limit) && not limit.IsReadOnly then limit.MaxRequestBodySize <- Nullable 65536L
            return! next.Invoke(ctx)
        } :> System.Threading.Tasks.Task)) |> ignore

        // Authentication first so the rate limiter can partition per user and
        // the CSRF guard sees the authenticated context.
        app.UseAuthentication() |> ignore
        app.UseAuthorization() |> ignore

        // Before the limiter: a hostile page must not be able to use up the sign-in
        // allowance of the visitor whose browser it controls.
        // CSRF defense-in-depth: reject state-changing /api requests whose
        // Origin/Referer isn't same-origin (SameSite=Strict cookies alone don't
        // cover sibling subdomains under the shared parent domain).
        app.Use(fun (ctx: HttpContext) (next: RequestDelegate) ->
            task {
                if Security.isGuardedRequest ctx && not (Security.requestOriginAllowed allowedHosts ctx) then
                    ctx.Response.StatusCode <- 403
                    ctx.Response.ContentType <- "application/json"
                    do! ctx.Response.WriteAsync("{\"error\":\"Cross-origin request blocked\"}")
                else
                    return! next.Invoke(ctx)
            } :> System.Threading.Tasks.Task
        ) |> ignore
        app.UseRateLimiter() |> ignore

        // Readable addresses for the static pages.
        app.Use(fun (ctx: HttpContext) (next: RequestDelegate) ->
            match pages |> Map.tryFind ctx.Request.Path.Value with
            | Some file when HttpMethods.IsGet ctx.Request.Method || HttpMethods.IsHead ctx.Request.Method -> ctx.Request.Path <- PathString file
            | _ -> ()
            next.Invoke ctx) |> ignore

        let staticFileOptions = Microsoft.AspNetCore.Builder.StaticFileOptions()
        staticFileOptions.FileProvider <- new Microsoft.Extensions.FileProviders.PhysicalFileProvider(publicDir)
        // .yaml has no default content-type mapping and would otherwise fall
        // through to the (authenticated) API routes.
        let contentTypes = Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider()
        contentTypes.Mappings[".yaml"] <- "application/yaml"
        contentTypes.Mappings[".yml"] <- "application/yaml"
        staticFileOptions.ContentTypeProvider <- contentTypes
        staticFileOptions.OnPrepareResponse <- fun context ->
            // Without no-transform, Cloudflare adds an analytics script to pages, which the policy above then blocks.
            context.Context.Response.Headers.CacheControl <-
                match IO.Path.GetExtension context.File.Name with
                | ".woff2" -> "public, max-age=31536000, immutable"
                | ".html" -> "no-cache, no-transform"
                | _ -> "no-cache"
        app.UseStaticFiles(staticFileOptions) |> ignore

        app.UseGiraffe(webApp)
        
        app.Run()
        0
