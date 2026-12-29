namespace FinanceAnomalyDetector

open System
open System.Collections.Generic
open System.Globalization
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Dapper
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

module ImportWorkflow =
    [<CLIMutable>]
    type private StoredRow = { RowNumber : int; ExpenseJson : string; RowStatus : string; ErrorsJson : string }

    let private fingerprint (dto: ExpenseDto) =
        let text (value: string) = if isNull value then "" else value.Trim()
        let parts = [|dto.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); dto.Amount.ToString("G29",CultureInfo.InvariantCulture)
                      (text dto.Currency).ToUpperInvariant(); (text dto.Merchant).ToUpperInvariant(); text dto.Description|]
        JsonSerializer.Serialize(parts) |> Encoding.UTF8.GetBytes |> SHA256.HashData |> Convert.ToHexString

    let private existingKeys (conn: SqliteConnection) (tx: SqliteTransaction) userId =
        let keys = HashSet<string>(StringComparer.Ordinal)
        for expense in conn.Query<Expense>("SELECT * FROM Expenses WHERE UserId=@UserId", {|UserId=userId|}, tx, buffered=false) do
            let dto : ExpenseDto = {Amount=expense.Amount; Currency=expense.Currency; Merchant=expense.Merchant; Category=expense.Category; Description=expense.Description; Date=expense.Date}
            keys.Add(fingerprint dto) |> ignore
        keys

    let private loadRows (conn: SqliteConnection) (tx: SqliteTransaction) batchId =
        conn.Query<StoredRow>("SELECT RowNumber,ExpenseJson,RowStatus,ErrorsJson FROM ImportRows WHERE BatchId=@Id ORDER BY RowNumber", {|Id=batchId|}, tx)
        |> Seq.map (fun r ->
            { RowNumber=r.RowNumber; Status=r.RowStatus
              Expense=(if r.ExpenseJson="" then None else Some(JsonSerializer.Deserialize<ExpenseDto>(r.ExpenseJson)))
              Errors=JsonSerializer.Deserialize<string array>(r.ErrorsJson) |> List.ofArray }) |> List.ofSeq

    let private markDuplicates (keys: HashSet<string>) (rows: CsvPreviewRow list) =
        rows |> List.map (fun row -> match row.Expense with
                                     | Some dto when not (keys.Add(fingerprint dto)) -> {row with Status="duplicate"}
                                     | _ -> row)

    let batchView (batch: ImportBatch) =
        {| id=batch.Id; fileName=batch.FileName; status=batch.Status
           createdAt=DateTime.SpecifyKind(batch.CreatedAt,DateTimeKind.Utc); expiresAt=DateTime.SpecifyKind(batch.ExpiresAt,DateTimeKind.Utc)
           validRows=batch.ValidRows; invalidRows=batch.InvalidRows; ignoredRows=batch.IgnoredRows; duplicateRows=batch.DuplicateRows
           importedRows=batch.ImportedRows; skippedDuplicates=batch.SkippedDuplicates
           undoDeletedRows=batch.UndoDeletedRows; undoPreservedRows=batch.UndoPreservedRows |}

    let private findBatch (conn: SqliteConnection) (tx: SqliteTransaction) userId batchId =
        conn.Query<ImportBatch>("SELECT * FROM ImportBatches WHERE Id=@Id AND UserId=@UserId", {|Id=batchId;UserId=userId|},tx) |> Seq.tryHead

    let private previewView (batch: ImportBatch) (rows: CsvPreviewRow list) =
        let totals = rows |> List.choose (fun r -> r.Expense |> Option.map (fun e -> r.Status,e)) |> List.groupBy (fun (_,e) -> e.Currency)
                     |> List.map (fun (currency,entries) ->
                         let ready = entries |> List.filter (fun (status,_) -> status="ready")
                         {| currency=currency; readyRows=ready.Length; readyAmount=ready |> List.sumBy (fun (_,e) -> e.Amount)
                            allRows=entries.Length; allAmount=entries |> List.sumBy (fun (_,e) -> e.Amount) |})
        {| batch=batchView batch; rows=rows |> List.truncate 100; displayLimit=100; totals=totals
           readyRows=rows |> List.filter (fun r -> r.Status="ready") |> List.length
           duplicateRows=rows |> List.filter (fun r -> r.Status="duplicate") |> List.length |}

    let pruneExpired () =
        use conn = new SqliteConnection(Storage.connectionString)
        conn.Execute("DELETE FROM ImportBatches WHERE Status='preview' AND ExpiresAt<=@Now", {|Now=DateTime.UtcNow|}) |> ignore

    let createPreview userId (fileName: string) (parsed: BankCsv.Parsed) =
        let categoryRules = Planning.rules userId
        let categorized (row: CsvPreviewRow) =
            match row.Expense |> Option.bind (fun e -> Planning.ruleFor categoryRules e.Merchant) with
            | Some rule -> { row with Expense = row.Expense |> Option.map (fun e -> { e with Category = rule.Category }) }
            | None -> row
        use conn = new SqliteConnection(Storage.connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        let now = DateTime.UtcNow
        conn.Execute("DELETE FROM ImportBatches WHERE Status='preview' AND (UserId=@UserId OR ExpiresAt<=@Now)", {|UserId=userId;Now=now|},tx) |> ignore
        let pending = conn.QuerySingle<int>("SELECT COUNT(*) FROM ImportRows", transaction=tx)
        if Storage.storageIsFull conn tx then
            Error (409,"The service has reached its storage limit. Nothing was added; existing records stay available.")
        elif pending + parsed.Rows.Length > 100000 then
            Error (429,"Import preview capacity is busy. Try again after existing previews expire.")
        else
            let rows = markDuplicates (existingKeys conn tx userId) (parsed.Rows |> List.map categorized)
            let name = fileName.Replace('\\','/').Split('/') |> Array.last
            let safeName = name |> Seq.filter (Char.IsControl >> not) |> Seq.truncate 100 |> Seq.toArray |> String
            let batch = { Id=Guid.NewGuid().ToString("N"); UserId=userId; FileName=if safeName="" then "import.csv" else safeName
                          Status="preview"; CreatedAt=now; ExpiresAt=now.AddMinutes(15.0)
                          ValidRows=rows |> List.filter (fun r -> r.Expense.IsSome) |> List.length
                          InvalidRows=rows |> List.filter (fun r -> r.Status="invalid") |> List.length
                          IgnoredRows=rows |> List.filter (fun r -> r.Status="ignored") |> List.length
                          DuplicateRows=rows |> List.filter (fun r -> r.Status="duplicate") |> List.length
                          ImportedRows=0; SkippedDuplicates=0; UndoDeletedRows=0; UndoPreservedRows=0 }
            conn.Execute("""INSERT INTO ImportBatches(Id,UserId,FileName,Status,CreatedAt,ExpiresAt,ValidRows,InvalidRows,IgnoredRows,DuplicateRows)
                VALUES(@Id,@UserId,@FileName,@Status,@CreatedAt,@ExpiresAt,@ValidRows,@InvalidRows,@IgnoredRows,@DuplicateRows)""",batch,tx) |> ignore
            for row in rows do
                conn.Execute("INSERT INTO ImportRows(BatchId,RowNumber,ExpenseJson,RowStatus,ErrorsJson) VALUES(@Id,@Row,@Expense,@Status,@Errors)",
                    {|Id=batch.Id;Row=row.RowNumber;Expense=row.Expense |> Option.map (fun e -> JsonSerializer.Serialize(e)) |> Option.defaultValue ""
                      Status=(if row.Expense.IsSome then "ready" else row.Status);Errors=JsonSerializer.Serialize(Array.ofList row.Errors)|},tx) |> ignore
            tx.Commit()
            Ok (previewView batch rows)

    let getPreview userId batchId =
        use conn = new SqliteConnection(Storage.connectionString)
        conn.Open()
        use tx = conn.BeginTransaction(deferred=true)
        match findBatch conn tx userId batchId with
        | None -> Error (404,"Import preview not found.")
        | Some batch when batch.Status<>"preview" -> Error (409,"This preview has already been committed or undone.")
        | Some batch when batch.ExpiresAt<=DateTime.UtcNow -> Error (410,"This preview expired. Upload the file again.")
        | Some batch -> Ok (previewView batch (loadRows conn tx batchId |> markDuplicates (existingKeys conn tx userId)))

    let history userId =
        use conn = new SqliteConnection(Storage.connectionString)
        conn.Query<ImportBatch>("SELECT * FROM ImportBatches WHERE UserId=@UserId AND (Status<>'preview' OR ExpiresAt>@Now) ORDER BY CreatedAt DESC LIMIT 20", {|UserId=userId;Now=DateTime.UtcNow|})
        |> Seq.map batchView |> List.ofSeq

    let discard userId batchId =
        use conn = new SqliteConnection(Storage.connectionString)
        conn.Execute("DELETE FROM ImportBatches WHERE Id=@Id AND UserId=@UserId AND Status='preview'", {|Id=batchId;UserId=userId|}) > 0

    let commit userId batchId skipDuplicates =
        use conn = new SqliteConnection(Storage.connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        match findBatch conn tx userId batchId with
        | None -> Error (404,"Import preview not found.")
        | Some batch when batch.Status="imported" -> Ok (batchView batch)
        | Some batch when batch.Status<>"preview" -> Error (409,"This import has already been undone.")
        | Some batch when batch.ExpiresAt<=DateTime.UtcNow -> Error (410,"This preview expired. Upload the file again.")
        | Some batch ->
            let rows = loadRows conn tx batchId |> markDuplicates (existingKeys conn tx userId)
            let selected = rows |> List.filter (fun r -> r.Expense.IsSome && (not skipDuplicates || r.Status<>"duplicate"))
            let quota = Storage.quotaError conn tx userId selected.Length
            if selected.IsEmpty then Error (409,"No new valid expenses remain. Review the duplicate option or upload another file.")
            elif quota.IsSome then Error (409,quota.Value)
            else
                for row in selected do
                    let e = row.Expense.Value
                    conn.Execute("""INSERT INTO Expenses(UserId,Amount,Currency,Category,Merchant,Description,Date,CreatedAt,ImportBatchId,ImportUnedited)
                        VALUES(@UserId,@Amount,@Currency,@Category,@Merchant,@Description,@Date,@Now,@BatchId,1)""",
                        {|UserId=userId; Amount=e.Amount; Currency=e.Currency; Category=e.Category; Merchant=e.Merchant; Description=e.Description; Date=e.Date; Now=DateTime.UtcNow; BatchId=batchId|},tx) |> ignore
                let updated = {batch with Status="imported"; ImportedRows=selected.Length; SkippedDuplicates=if skipDuplicates then rows |> List.filter (fun r -> r.Status="duplicate") |> List.length else 0}
                conn.Execute("UPDATE ImportBatches SET Status=@Status,ImportedRows=@ImportedRows,SkippedDuplicates=@SkippedDuplicates WHERE Id=@Id AND UserId=@UserId",updated,tx) |> ignore
                conn.Execute("DELETE FROM ImportRows WHERE BatchId=@Id", {|Id=batchId|},tx) |> ignore
                tx.Commit()
                Ok (batchView updated)

    let undo userId batchId =
        use conn = new SqliteConnection(Storage.connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        match findBatch conn tx userId batchId with
        | None -> Error (404,"Import not found.")
        | Some batch when batch.Status="undone" -> Ok (batchView batch)
        | Some batch when batch.Status<>"imported" -> Error (409,"Only a committed import can be undone.")
        | Some batch ->
            let p = {|UserId=userId; Id=batchId|}
            let preserved = conn.QuerySingle<int>("SELECT COUNT(*) FROM Expenses WHERE UserId=@UserId AND ImportBatchId=@Id AND ImportUnedited=0",p,tx)
            conn.Execute("""DELETE FROM Anomalies WHERE UserId=@UserId AND ExpenseId IN
                (SELECT Id FROM Expenses WHERE UserId=@UserId AND ImportBatchId=@Id AND ImportUnedited=1)""",p,tx) |> ignore
            let deleted = conn.Execute("DELETE FROM Expenses WHERE UserId=@UserId AND ImportBatchId=@Id AND ImportUnedited=1",p,tx)
            let updated = {batch with Status="undone"; UndoDeletedRows=deleted; UndoPreservedRows=preserved}
            conn.Execute("UPDATE ImportBatches SET Status=@Status,UndoDeletedRows=@UndoDeletedRows,UndoPreservedRows=@UndoPreservedRows WHERE Id=@Id AND UserId=@UserId",updated,tx) |> ignore
            tx.Commit()
            Ok (batchView updated)

type ImportPreviewCleanup(loggerFactory: ILoggerFactory) =
    inherit BackgroundService()
    override _.ExecuteAsync(cancellationToken) = task {
        let logger = loggerFactory.CreateLogger("ImportPreviewCleanup")
        try
            while not cancellationToken.IsCancellationRequested do
                try
                    ImportWorkflow.pruneExpired()
                    Accounts.pruneSessions DateTime.UtcNow
                    Accounts.removeExpiredGuests DateTime.UtcNow
                with _ -> logger.LogWarning("Expired import cleanup deferred; the database may be busy.")
                do! System.Threading.Tasks.Task.Delay(TimeSpan.FromMinutes(1.0), cancellationToken)
        with :? OperationCanceledException -> ()
    }
