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
    let errorHandler (ex: Exception) (logger: ILogger) =
        logger.LogError(ex, "An unhandled exception has occurred while executing the request.")
        clearResponse >=> setHttpHeader "Cache-Control" "no-store" >=> setStatusCode 500 >=> json {| error = "Internal server error" |}

    let authChallenge : HttpHandler =
        setStatusCode 401 >=> json {| error = "Unauthorized" |}

    let getUserId (ctx: HttpContext) =
        let claim = ctx.User.FindFirst(ClaimTypes.NameIdentifier)
        if isNull claim then 0 else int claim.Value

    /// Binds the request body as JSON, mapping malformed payloads to a 400
    /// instead of letting the exception surface as a 500.
    let tryBindJson<'T> (ctx: HttpContext) =
        task {
            try
                let! dto = ctx.BindJsonAsync<'T>()
                return if isNull (box dto) then Error "JSON body must be an object" else Ok dto
            with _ ->
                return Error "Invalid JSON body"
        }

    let badRequest (message: string) : HttpHandler =
        setStatusCode 400 >=> json {| error = message |}

    /// Kicks off anomaly detection in the background after a data change.
    let scheduleDetection (ctx: HttpContext) =
        let logger = ctx.GetLogger("AnomalyEngine")
        AnomalyEngine.triggerBackgroundRun
            (fun ex -> logger.LogError(ex, "Background anomaly detection failed"))
            (getUserId ctx)

    let signInUser (ctx: HttpContext) (user: User) =
        let claims = [|
            Claim(ClaimTypes.Name, user.Username)
            Claim(ClaimTypes.NameIdentifier, user.Id.ToString())
            Claim("session_version", user.SessionVersion)
        |]
        let identity = ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)
        ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, ClaimsPrincipal(identity))

    /// A valid BCrypt hash verified against when the username doesn't exist,
    /// so login timing doesn't reveal whether an account is registered.
    let private dummyPasswordHash =
        lazy (BCrypt.Net.BCrypt.HashPassword("finance-anomaly-detector-nonexistent-user"))

    let loginHandler : HttpHandler =
        fun next ctx ->
            task {
                match! tryBindJson<LoginRequest> ctx with
                | Error msg -> return! badRequest msg next ctx
                | Ok dto when not (Validation.validLogin dto) ->
                    return! badRequest "Username and password are required and must be within length limits" next ctx
                | Ok dto ->
                    match Storage.getUserByUsername dto.Username with
                    | Some user when BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash) ->
                        do! signInUser ctx user
                        return! json {| status = "success" |} next ctx
                    | Some _ ->
                        return! (setStatusCode 401 >=> json {| error = "Invalid credentials" |}) next ctx
                    | None ->
                        // Spend a comparable bcrypt verify to equalize timing.
                        BCrypt.Net.BCrypt.Verify(dto.Password, dummyPasswordHash.Value) |> ignore
                        return! (setStatusCode 401 >=> json {| error = "Invalid credentials" |}) next ctx
            }

    let registerHandler : HttpHandler =
        fun next ctx ->
            task {
                match! tryBindJson<LoginRequest> ctx with
                | Error msg -> return! badRequest msg next ctx
                | Ok dto ->
                    match Validation.validateRegistration dto.Username dto.Password with
                    | Error errors ->
                        return! (setStatusCode 400 >=> json {| errors = errors |}) next ctx
                    | Ok () ->
                        match Storage.getUserByUsername dto.Username with
                        | Some _ ->
                            return! badRequest "Username already exists" next ctx
                        | None ->
                            try
                                let hash = BCrypt.Net.BCrypt.HashPassword(dto.Password)
                                let user = Storage.createUser dto.Username hash
                                do! signInUser ctx user
                                return! json {| status = "success" |} next ctx
                            with :? Microsoft.Data.Sqlite.SqliteException ->
                                // Unique constraint race between the check and the insert.
                                return! badRequest "Username already exists" next ctx
            }

    let logoutHandler : HttpHandler =
        fun next ctx ->
            task {
                do! ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                return! json {| status = "success" |} next ctx
            }

    let getHealth : HttpHandler =
        fun next ctx -> json {| status = "OK" |} next ctx
        
    let private tryParseDate (value: string) =
        match DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None) with
        | true, d -> Some d
        | _ -> None

    let private currencyParam (ctx: HttpContext) =
        ctx.TryGetQueryStringValue "currency" |> Option.filter (String.IsNullOrWhiteSpace >> not)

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
            if currency |> Option.exists (fun c -> not (System.Text.RegularExpressions.Regex.IsMatch(c, "^[A-Z]{3}$"))) then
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

    /// Bounds the memory of analytics: a request that waits too long gets a clear
    /// answer instead of exhausting the process.
    let private analyticsWait = TimeSpan.FromSeconds 15.0

    let private analyticsBusy : HttpHandler =
        setHttpHeader "Retry-After" "5" >=> setStatusCode 503 >=> json {| error = "Analytics are busy. Please retry shortly." |}

    let withAnalyticsGate (handler: HttpHandler) : HttpHandler =
        fun next ctx -> task {
            match! HistoryGate.tryRun (getUserId ctx) analyticsWait ctx.RequestAborted (fun () -> handler next ctx) with
            | Some result -> return result
            | None -> return! analyticsBusy next ctx
        }

    let conflict (message: string) : HttpHandler =
        setStatusCode 409 >=> json {| error = message |}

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
                | _ -> DateTime.UtcNow.ToString("yyyy-MM")
            if System.Text.RegularExpressions.Regex.IsMatch(month, @"^\d{4}-(0[1-9]|1[0-2])$") then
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
            let expenses = DemoData.generate userId DateTime.UtcNow
            match Storage.seedDemo userId expenses DemoData.budgets with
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

    let changePasswordHandler : HttpHandler =
        fun next ctx ->
            task {
                match! tryBindJson<ChangePasswordRequest> ctx with
                | Error msg -> return! badRequest msg next ctx
                | Ok dto ->
                    match Storage.getUserById (getUserId ctx) with
                    | Some user when not (String.IsNullOrEmpty dto.OldPassword) && dto.OldPassword.Length <= 128 && BCrypt.Net.BCrypt.Verify(dto.OldPassword, user.PasswordHash) ->
                        match Validation.validatePassword dto.NewPassword with
                        | Error errors ->
                            return! (setStatusCode 400 >=> json {| errors = errors |}) next ctx
                        | Ok () ->
                            Storage.updatePassword user.Id (BCrypt.Net.BCrypt.HashPassword(dto.NewPassword)) |> ignore
                            do! signInUser ctx (Storage.getUserById user.Id).Value
                            return! json {| status = "success" |} next ctx
                    | _ ->
                        return! (setStatusCode 400 >=> json {| error = "Current password is incorrect" |}) next ctx
            }
        
    let revokeSessionsHandler : HttpHandler =
        fun next ctx -> task {
            Storage.revokeSessions (getUserId ctx) |> ignore
            do! ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
            return! json {| status = "success" |} next ctx
        }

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

    let getAnomaliesHandler : HttpHandler =
        fun next ctx -> json (Storage.getAnomalies (getUserId ctx)) next ctx

    // Bound simultaneous CSV parsing/commits independently of per-user throttling.
    let private importGate = new System.Threading.SemaphoreSlim(2,2)

    let withImportGate (handler: HttpHandler) : HttpHandler =
        fun next ctx -> task {
            let! acquired = importGate.WaitAsync(0,ctx.RequestAborted)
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
                        return! json (BankCsv.inspect delimiter reader) next ctx
                    else
                        let raw = form["options"].ToString()
                        if raw.Length>8192 then return! badRequest "CSV options are too large." next ctx
                        else
                            let options = System.Text.Json.JsonSerializer.Deserialize<CsvOptions>(raw, System.Text.Json.JsonSerializerOptions(PropertyNameCaseInsensitive=true))
                            let parsed = BankCsv.parse options reader
                            match ImportWorkflow.createPreview (getUserId ctx) file.FileName parsed with
                            | Ok result -> return! json result next ctx
                            | Error (code,message) -> return! (setStatusCode code >=> json {|error=message|}) next ctx
            with
            | :? System.Text.DecoderFallbackException -> return! badRequest "The file must use UTF-8 encoding." next ctx
            | :? System.Text.Json.JsonException -> return! badRequest "Column mapping and import options must be valid JSON." next ctx
            | :? CsvHelper.CsvHelperException -> return! badRequest "The CSV could not be read. Check quoting, delimiters and the 2,048-character field limit." next ctx
            | :? ArgumentException as ex -> return! badRequest ex.Message next ctx
            | :? InvalidDataException -> return! badRequest "Malformed or oversized multipart upload." next ctx
            | :? BadHttpRequestException as ex -> return! (setStatusCode ex.StatusCode >=> json {|error="The upload exceeds request limits or is malformed."|}) next ctx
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
                    if not (Validation.isValidString 100 dto.Category) then
                        return! badRequest "Category is required and max 100 chars." next ctx
                    elif not (Validation.isValidAmount dto.LimitAmount) then
                        return! badRequest "Limit must be between 0 and 100,000,000." next ctx
                    elif isNull dto.Currency || not (System.Text.RegularExpressions.Regex.IsMatch(dto.Currency, "^[A-Za-z]{3}$")) then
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
                route "/api/anomalies" >=> getAnomaliesHandler
                route "/api/recurring" >=> withAnalyticsGate getRecurringHandler
                route "/api/insights" >=> withAnalyticsGate getInsightsHandler
                route "/api/integrations/csharp" >=> withAnalyticsGate getCSharpHandler
                route "/api/stats" >=> withAnalyticsGate getStatsHandler
                route "/api/categories" >=> withAnalyticsGate getCategoriesHandler
                route "/api/currencies" >=> withAnalyticsGate getCurrenciesHandler
                route "/api/trends" >=> withAnalyticsGate getTrendsHandler
                route "/api/budgets" >=> withAnalyticsGate getBudgetsHandler
                route "/api/reports/monthly" >=> withAnalyticsGate getMonthlyReportHandler
                route "/api/me" >=> fun next ctx -> json {| username = ctx.User.Identity.Name |} next ctx
            ]
            POST >=> choose [
                route "/api/imports/inspect" >=> bankCsvHandler false
                route "/api/imports/preview" >=> bankCsvHandler true
                routef "/api/imports/%s/commit" commitImportHandler
                routef "/api/imports/%s/undo" undoImportHandler
                route "/api/expenses" >=> postExpenseHandler
                route "/api/expenses/import-csv" >=> importCsvHandler
                route "/api/anomalies/run" >=> runAnomaliesHandler
                route "/api/budgets" >=> postBudgetHandler
                route "/api/demo-data" >=> loadDemoDataHandler
                route "/api/account/change-password" >=> changePasswordHandler
                route "/api/account/revoke-sessions" >=> revokeSessionsHandler
                route "/api/integrations/csharp/connect" >=> connectCSharpHandler
                route "/api/integrations/csharp/sync" >=> synchronizeCSharp None
            ]
            PUT >=> choose [
                routef "/api/expenses/%i" putExpenseHandler
            ]
            DELETE >=> choose [
                routef "/api/imports/%s" discardImportHandler
                route "/api/integrations/csharp" >=> disconnectCSharpHandler
                routef "/api/integrations/csharp/alerts/%s" dismissCSharpPriceHandler
                routef "/api/expenses/%i" deleteExpenseHandler
                routef "/api/budgets/%s" deleteBudgetHandler
            ]
            PATCH >=> choose [
                routef "/api/anomalies/%i/resolve" patchAnomalyHandler
            ]
        ]

    let webApp =
        choose [
            GET >=> route "/health" >=> getHealth
            POST >=> route "/api/login" >=> loginHandler
            POST >=> route "/api/register" >=> registerHandler
            POST >=> route "/api/logout" >=> logoutHandler
            apiRoutes
        ]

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
                    if path = "/api/register" then
                        limited (TimeSpan.FromHours 1.0) ("register:" + ip) 10
                    elif path = "/api/login" then
                        fixedWindow ("auth:" + ip) 10
                    elif path.StartsWith("/api/imports") || path.StartsWith("/api/integrations/csharp") || path = "/api/account/change-password" || path = "/api/account/revoke-sessions" || path = "/api/anomalies/run" || path = "/api/demo-data" || path = "/api/expenses/import-csv" then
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
                       let principal = context.Principal
                       let idClaim = principal.FindFirst(ClaimTypes.NameIdentifier)
                       let stampClaim = principal.FindFirst("session_version")
                       let valid =
                           if isNull idClaim || isNull stampClaim then false
                           else
                               match Int32.TryParse idClaim.Value with
                               | true, id ->
                                   match Storage.getUserById id with
                                   | Some user -> user.SessionVersion = stampClaim.Value
                                   | None -> false
                               | _ -> false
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
            headers.ContentSecurityPolicy <- "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'"
            headers["X-Content-Type-Options"] <- "nosniff"
            headers["Referrer-Policy"] <- "strict-origin-when-cross-origin"
            headers["X-Frame-Options"] <- "DENY"
            headers["Permissions-Policy"] <- "geolocation=(), microphone=(), camera=()"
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
        app.UseRateLimiter() |> ignore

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

        // Map friendly routes to static documents before the static file middleware
        // runs, and attach a strict CSP (all scripts and styles are self-hosted).
        app.Use(fun (context: HttpContext) (next: RequestDelegate) ->
            task {
                if context.Request.Path.Value = "/" then
                    context.Request.Path <- PathString("/index.html")
                if context.Request.Path.Value = "/docs" then
                    context.Request.Path <- PathString("/docs.html")
                let headers = context.Response.Headers
                headers.ContentSecurityPolicy <-
                    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'"
                // Present regardless of the proxy in front, so security doesn't
                // depend on a particular nginx vhost's add_header block.
                headers["X-Content-Type-Options"] <- "nosniff"
                headers["Referrer-Policy"] <- "strict-origin-when-cross-origin"
                headers["X-Frame-Options"] <- "DENY"
                return! next.Invoke(context)
            } :> System.Threading.Tasks.Task
        ) |> ignore

        let staticFileOptions = Microsoft.AspNetCore.Builder.StaticFileOptions()
        staticFileOptions.FileProvider <- new Microsoft.Extensions.FileProviders.PhysicalFileProvider(publicDir)
        // .yaml has no default content-type mapping and would otherwise fall
        // through to the (authenticated) API routes.
        let contentTypes = Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider()
        contentTypes.Mappings[".yaml"] <- "application/yaml"
        contentTypes.Mappings[".yml"] <- "application/yaml"
        staticFileOptions.ContentTypeProvider <- contentTypes
        staticFileOptions.OnPrepareResponse <- fun context ->
            context.Context.Response.Headers.CacheControl <- "no-cache"
        app.UseStaticFiles(staticFileOptions) |> ignore

        app.UseGiraffe(webApp)
        
        app.Run()
        0
