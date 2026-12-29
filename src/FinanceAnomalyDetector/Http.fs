namespace FinanceAnomalyDetector

open System
open System.Security.Claims
open Giraffe
open Microsoft.AspNetCore.Http

/// Helpers shared by the route modules.
module Http =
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

    /// Only the sample data depends on it; answers are in English and the interface translates them.
    let prefersRomanian (ctx: HttpContext) =
        ctx.Request.Headers.AcceptLanguage.ToString().StartsWith("ro", StringComparison.OrdinalIgnoreCase)

    let failWith (status: int) (message: string) : HttpHandler =
        setStatusCode status >=> json {| error = message |}

    let badRequest message : HttpHandler = failWith 400 message
    let conflict message : HttpHandler = failWith 409 message
    let notFound (what: string) = failWith 404 (what + " not found")
    let success : HttpHandler = json {| status = "success" |}

    let validationErrors (errors: string list) : HttpHandler =
        setStatusCode 400 >=> json {| errors = errors |}

    /// Binds the body, then runs the handler for it.
    let withBody<'T> (handler: 'T -> HttpHandler) : HttpHandler =
        fun next ctx -> task {
            match! tryBindJson<'T> ctx with
            | Error message -> return! badRequest message next ctx
            | Ok dto -> return! handler dto next ctx
        }

    /// Kicks off anomaly detection in the background after a data change.
    let scheduleDetection (ctx: HttpContext) =
        let logger = ctx.GetLogger("AnomalyEngine")
        AnomalyEngine.triggerBackgroundRun
            (fun ex -> Microsoft.Extensions.Logging.LoggerExtensions.LogError(logger, ex, "Background anomaly detection failed"))
            (getUserId ctx)

    let analyticsWait = TimeSpan.FromSeconds 15.0

    let analyticsBusy : HttpHandler =
        setHttpHeader "Retry-After" "5" >=> failWith 503 "Analytics are busy. Please retry shortly."

    /// Bounds the memory of analytics: a request that waits too long gets a clear
    /// answer instead of exhausting the process.
    let withAnalyticsGate (handler: HttpHandler) : HttpHandler =
        fun next ctx -> task {
            match! HistoryGate.tryRun (getUserId ctx) analyticsWait ctx.RequestAborted (fun () -> handler next ctx) with
            | Some result -> return result
            | None -> return! analyticsBusy next ctx
        }
