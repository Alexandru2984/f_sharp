[<Xunit.Collection("storage")>]
module StorageEngineTests

open System
open System.IO
open Xunit
open FinanceAnomalyDetector
open TestHelpers
open Dapper
open Microsoft.Data.Sqlite

// All storage-touching tests belong to this collection: Storage keeps one
// process-wide connection string, so they must share the same temp database.
let private dbPath = Path.Combine(AppContext.BaseDirectory, sprintf "fad-tests-%O.db" (Guid.NewGuid()))

// Module-level `do` in libraries only runs on first *value* access, which
// xUnit's function-only discovery never triggers - hence an explicit lazy.
let private initDb =
    lazy (
        Storage.configure dbPath
        Storage.initDb ())

let freshUser () =
    initDb.Force()
    let user = Storage.createUser (sprintf "user_%O" (Guid.NewGuid())) "hash"
    user.Id

let private previewImport userId dtos =
    let parsed : BankCsv.Parsed = {Rows=dtos |> List.mapi (fun i dto -> {RowNumber=i+2;Status="ready";Expense=Some dto;Errors=[]});TotalRows=dtos.Length;Headers=[||]}
    match ImportWorkflow.createPreview userId "bank.csv" parsed with Ok p -> p | Error e -> failwithf "%A" e

let private ok = function Ok value -> value | Error error -> failwithf "%A" error

[<Fact>]
let ``preview saves no expenses and detects existing and within-file duplicates`` () =
    let user = freshUser()
    let dto = mkDto 10m "Food" "Shop" (DateTime(2026,11,3))
    Storage.insertExpense user dto |> ignore
    let newDto = {dto with Amount=20m}
    let preview = previewImport user [dto;newDto;newDto]
    Assert.Equal(2,preview.duplicateRows)
    Assert.Equal(1,preview.readyRows)
    Assert.Single(Storage.getExpenseHistory user) |> ignore
    let receipt = ImportWorkflow.commit user preview.batch.id true |> ok
    Assert.Equal(1,receipt.importedRows)
    Assert.Equal(2,receipt.skippedDuplicates)
    Assert.Equal(2,(Storage.getExpenseHistory user).Length)

[<Fact>]
let ``preview and commit are tenant scoped and replay is idempotent`` () =
    let owner, other = freshUser(),freshUser()
    let preview = previewImport owner [mkDto 12m "Food" "Shop" (DateTime(2026,11,3))]
    Assert.True(ImportWorkflow.getPreview other preview.batch.id |> Result.isError)
    Assert.True(ImportWorkflow.commit other preview.batch.id false |> Result.isError)
    ImportWorkflow.commit owner preview.batch.id true |> ok |> ignore
    ImportWorkflow.commit owner preview.batch.id false |> ok |> ignore
    Assert.Single(Storage.getExpenseHistory owner) |> ignore
    Assert.Empty(Storage.getExpenseHistory other)
    Assert.Empty(ImportWorkflow.history other)
    Assert.True(ImportWorkflow.undo other preview.batch.id |> Result.isError)

[<Fact>]
let ``duplicate check is repeated atomically at commit time`` () =
    let user = freshUser()
    let dto = mkDto 10m "Food" "Shop" (DateTime(2026,11,3))
    let preview = previewImport user [dto;{dto with Amount=25m}]
    Storage.insertExpense user dto |> ignore
    let receipt = ImportWorkflow.commit user preview.batch.id true |> ok
    Assert.Equal(1,receipt.importedRows)
    Assert.Equal(1,receipt.skippedDuplicates)

[<Fact>]
let ``legacy null descriptions match empty imported descriptions`` () =
    let user = freshUser()
    let dto = mkDto 10m "Food" "Shop" (DateTime(2026,11,3))
    Storage.insertExpense user {dto with Description=null;Currency="usd"} |> ignore
    let preview = previewImport user [dto;{dto with Amount=20m}]
    Assert.Equal(1,preview.duplicateRows)
    let receipt = ImportWorkflow.commit user preview.batch.id true |> ok
    Assert.Equal(1,receipt.importedRows)
    Assert.Equal(1,receipt.skippedDuplicates)

[<Fact>]
let ``explicit duplicate inclusion keeps legitimate repeated payments`` () =
    let user = freshUser()
    let dto = mkDto 10m "Food" "Shop" (DateTime(2026,11,3))
    let preview = previewImport user [dto;dto]
    let receipt = ImportWorkflow.commit user preview.batch.id false |> ok
    Assert.Equal(2,receipt.importedRows)
    Assert.Equal(0,receipt.skippedDuplicates)

[<Fact>]
let ``undo preserves edited and manually entered expenses and can be retried`` () =
    let user = freshUser()
    let dto = mkDto 10m "Food" "Imported" (DateTime(2026,11,3))
    let preview = previewImport user [dto;{dto with Amount=20m}]
    ImportWorkflow.commit user preview.batch.id false |> ok |> ignore
    let edited = Storage.getExpenseHistory user |> List.find (fun e -> e.Amount=10m)
    Storage.updateExpense user edited.Id {dto with Category="Reviewed"} |> ignore
    Storage.insertExpense user {dto with Merchant="Manual"} |> ignore
    let undone = ImportWorkflow.undo user preview.batch.id |> ok
    Assert.Equal(1,undone.undoDeletedRows)
    Assert.Equal(1,undone.undoPreservedRows)
    Assert.Equal(2,(Storage.getExpenseHistory user).Length)
    let repeated = ImportWorkflow.undo user preview.batch.id |> ok
    Assert.Equal(undone.undoDeletedRows,repeated.undoDeletedRows)
    Assert.True(ImportWorkflow.commit user preview.batch.id true |> Result.isError)

[<Fact>]
let ``expired previews are rejected and cleanup removes their staged rows`` () =
    let user = freshUser()
    let preview = previewImport user [mkDto 10m "Food" "Shop" (DateTime(2026,11,3))]
    use conn = new SqliteConnection(Storage.connectionString)
    conn.Execute("UPDATE ImportBatches SET ExpiresAt=@Expired WHERE Id=@Id", {|Expired=DateTime.UtcNow.AddHours(-1.0);Id=preview.batch.id|}) |> ignore
    Assert.True(ImportWorkflow.commit user preview.batch.id false |> Result.isError)
    ImportWorkflow.pruneExpired()
    Assert.Equal(0,conn.QuerySingle<int>("SELECT COUNT(*) FROM ImportRows WHERE BatchId=@Id", {|Id=preview.batch.id|}))

[<Fact>]
let ``only one pending preview per user is retained`` () =
    let user = freshUser()
    let dto = mkDto 10m "Food" "Shop" (DateTime(2026,11,3))
    let first = previewImport user [dto]
    let second = previewImport user [dto]
    Assert.True(ImportWorkflow.getPreview user first.batch.id |> Result.isError)
    Assert.Equal(second.batch.id,(ImportWorkflow.getPreview user second.batch.id |> ok).batch.id)

[<Fact>]
let ``discard removes only owned pending data and cannot delete committed history`` () =
    let owner,other = freshUser(),freshUser()
    let dto = mkDto 10m "Food" "Shop" (DateTime(2026,11,3))
    let preview = previewImport owner [dto]
    Assert.False(ImportWorkflow.discard other preview.batch.id)
    Assert.True(ImportWorkflow.discard owner preview.batch.id)
    Assert.True(ImportWorkflow.getPreview owner preview.batch.id |> Result.isError)
    let next = previewImport owner [dto]
    ImportWorkflow.commit owner next.batch.id true |> ok |> ignore
    Assert.False(ImportWorkflow.discard owner next.batch.id)
    Assert.Single(Storage.getExpenseHistory owner) |> ignore

[<Fact>]
let ``persisted preview times are returned explicitly in UTC`` () =
    let user = freshUser()
    let preview = previewImport user [mkDto 10m "Food" "Shop" (DateTime(2026,11,3))]
    let loaded = ImportWorkflow.getPreview user preview.batch.id |> ok
    Assert.Equal(DateTimeKind.Utc,loaded.batch.expiresAt.Kind)
    Assert.Equal(DateTimeKind.Utc,(ImportWorkflow.history user).Head.createdAt.Kind)

[<Fact>]
let ``database trigger protects edits from an older rollback binary`` () =
    let user = freshUser()
    let preview = previewImport user [mkDto 10m "Food" "Shop" (DateTime(2026,11,3))]
    ImportWorkflow.commit user preview.batch.id true |> ok |> ignore
    use conn = new SqliteConnection(Storage.connectionString)
    // This is the previous release's update shape, with no import-marker awareness.
    conn.Execute("UPDATE Expenses SET Category='Reviewed' WHERE UserId=@UserId", {|UserId=user|}) |> ignore
    let undone = ImportWorkflow.undo user preview.batch.id |> ok
    Assert.Equal(0,undone.undoDeletedRows)
    Assert.Equal(1,undone.undoPreservedRows)
    Assert.Single(Storage.getExpenseHistory user) |> ignore

[<Fact>]
let ``concurrent confirmations insert a batch exactly once`` () =
    let user = freshUser()
    let preview = previewImport user [mkDto 10m "Food" "Shop" (DateTime(2026,11,3))]
    let attempts = [| for _ in 1..2 -> System.Threading.Tasks.Task.Run(fun () -> ImportWorkflow.commit user preview.batch.id true) |]
    let results = System.Threading.Tasks.Task.WhenAll(attempts).GetAwaiter().GetResult()
    Assert.All(results,fun result -> Assert.True(Result.isOk result))
    Assert.Single(Storage.getExpenseHistory user) |> ignore

[<Fact>]
let ``createUser and getUserByUsername roundtrip`` () =
    initDb.Force()
    let name = sprintf "roundtrip_%O" (Guid.NewGuid())
    let created = Storage.createUser name "somehash"
    match Storage.getUserByUsername name with
    | Some found ->
        Assert.Equal(created.Id, found.Id)
        Assert.Equal("somehash", found.PasswordHash)
    | None -> failwith "user not found"

[<Fact>]
let ``updatePassword persists the new hash`` () =
    let userId = freshUser ()
    Assert.True(Storage.updatePassword userId "newhash")
    Assert.Equal("newhash", (Storage.getUserById userId).Value.PasswordHash)

[<Fact>]
let ``whole-number amounts survive the SQLite roundtrip`` () =
    let userId = freshUser ()
    Storage.insertExpense userId (mkDto 21m "Food" "KFC" (DateTime(2026, 6, 1))) |> ignore
    let stored = Assert.Single(Storage.getExpenseHistory userId)
    Assert.Equal(21m, stored.Amount)

[<Fact>]
let ``users only ever see their own data`` () =
    let alice = freshUser ()
    let bob = freshUser ()
    Storage.insertExpense alice (mkDto 10m "Food" "A" (DateTime(2026, 6, 1))) |> ignore
    Storage.insertExpense bob (mkDto 99m "Food" "B" (DateTime(2026, 6, 1))) |> ignore
    let aliceExpenses = Storage.getExpenseHistory alice
    Assert.Single(aliceExpenses) |> ignore
    Assert.Equal("A", aliceExpenses.Head.Merchant)

[<Fact>]
let ``queryExpenses paginates with a stable total`` () =
    let userId = freshUser ()
    for i in 1..25 do
        Storage.insertExpense userId (mkDto (decimal i) "Food" "M" (DateTime(2026, 6, 1).AddDays(float i))) |> ignore
    let query = { Page = 2; PageSize = 10; Category = None; Search = None; From = None; To = None; Currency = None; MinAmount = None; MaxAmount = None; Sort = "newest" }
    let page = Storage.queryExpenses userId query
    Assert.Equal(25, page.Total)
    Assert.Equal(10, page.Items.Length)
    Assert.Equal(2, page.Page)

[<Fact>]
let ``queryExpenses filters by category, search and date range`` () =
    let userId = freshUser ()
    Storage.insertExpense userId (mkDto 10m "Food" "KFC" (DateTime(2026, 6, 1))) |> ignore
    Storage.insertExpense userId (mkDto 20m "Travel" "Uber" (DateTime(2026, 6, 5))) |> ignore
    Storage.insertExpense userId (mkDto 30m "Food" "Cafe Luna" (DateTime(2026, 7, 1))) |> ignore
    let baseQuery = { Page = 1; PageSize = 50; Category = None; Search = None; From = None; To = None; Currency = None; MinAmount = None; MaxAmount = None; Sort = "newest" }

    Assert.Equal(2, (Storage.queryExpenses userId { baseQuery with Category = Some "Food" }).Total)
    Assert.Equal(1, (Storage.queryExpenses userId { baseQuery with Search = Some "luna" }).Total)
    let june = { baseQuery with From = Some (DateTime(2026, 6, 1)); To = Some (DateTime(2026, 7, 1)) }
    Assert.Equal(2, (Storage.queryExpenses userId june).Total)

[<Fact>]
let ``updateExpense only touches the owner's row`` () =
    let owner = freshUser ()
    let intruder = freshUser ()
    let expense = Storage.insertExpense owner (mkDto 10m "Food" "KFC" (DateTime(2026, 6, 1))) |> ok
    Assert.False(Storage.updateExpense intruder expense.Id (mkDto 1m "X" "Y" (DateTime(2026, 6, 1))))
    Assert.True(Storage.updateExpense owner expense.Id (mkDto 15m "Food" "KFC" (DateTime(2026, 6, 1))))
    Assert.Equal(15m, (Storage.getExpenseById owner expense.Id).Value.Amount)

[<Fact>]
let ``deleteExpense removes the expense and its anomalies`` () =
    let userId = freshUser ()
    let expense = Storage.insertExpense userId (mkDto 10m "Food" "KFC" (DateTime(2026, 6, 1, 2, 0, 0))) |> ok
    runAll userId |> ignore
    Assert.NotEmpty(Storage.getAnomalies userId) // NIGHT rule fired
    Assert.True(Storage.deleteExpense userId expense.Id)
    Assert.Empty(Storage.getExpenseHistory userId)
    Assert.Empty(Storage.getAnomalies userId)

[<Fact>]
let ``engine detects the seeded scenarios end to end`` () =
    let userId = freshUser ()
    // duplicate pair
    Storage.insertExpense userId (mkDto 42.5m "Food" "KFC" (DateTime(2026, 6, 10, 13, 0, 0))) |> ignore
    Storage.insertExpense userId (mkDto 42.5m "Food" "KFC" (DateTime(2026, 6, 10, 13, 4, 0))) |> ignore
    // night purchase
    Storage.insertExpense userId (mkDto 99m "Other" "Bar" (DateTime(2026, 6, 11, 2, 30, 0))) |> ignore
    // stable subscription, then a price hike
    for month in 3..5 do
        Storage.insertExpense userId (mkDto 15.99m "Entertainment" "Netflix" (DateTime(2026, month, 5, 10, 0, 0))) |> ignore
    Storage.insertExpense userId (mkDto 19.99m "Entertainment" "Netflix" (DateTime(2026, 6, 5, 10, 0, 0))) |> ignore
    let detected = runAll userId
    let anomalies = Storage.getAnomalies userId
    Assert.Equal(detected, anomalies.Length)
    Assert.Contains(anomalies, fun a -> a.RuleCode = "DUPLICATE")
    Assert.Contains(anomalies, fun a -> a.RuleCode = "NIGHT")
    Assert.Contains(anomalies, fun a -> a.RuleCode = "SUB_HIKE")

[<Fact>]
let ``resolved anomalies are never resurrected by a re-run`` () =
    let userId = freshUser ()
    Storage.insertExpense userId (mkDto 42.5m "Food" "KFC" (DateTime(2026, 6, 10, 13, 0, 0))) |> ignore
    Storage.insertExpense userId (mkDto 42.5m "Food" "KFC" (DateTime(2026, 6, 10, 13, 4, 0))) |> ignore
    runAll userId |> ignore

    let duplicate = Storage.getAnomalies userId |> List.find (fun a -> a.RuleCode = "DUPLICATE")
    Assert.True(Storage.resolveAnomaly userId duplicate.Id)

    runAll userId |> ignore
    let after = Storage.getAnomalies userId
    Assert.DoesNotContain(after, fun a -> a.RuleCode = "DUPLICATE")

[<Fact>]
let ``budgets upsert and delete`` () =
    let userId = freshUser ()
    Assert.True(Storage.setBudget userId "Food" "USD" 100m)
    Assert.True(Storage.setBudget userId "Food" "USD" 250m)
    let budget = Assert.Single(Storage.getBudgets userId)
    Assert.Equal(250m, budget.LimitAmount)
    Assert.True(Storage.deleteBudget userId "Food" "USD")
    Assert.False(Storage.deleteBudget userId "Food" "USD")

[<Fact>]
let ``password changes and global logout rotate persistent session version`` () =
    let userId = freshUser ()
    let first = (Storage.getUserById userId).Value.SessionVersion
    Assert.False(String.IsNullOrEmpty first)
    Storage.updatePassword userId "changed" |> ignore
    let second = (Storage.getUserById userId).Value.SessionVersion
    Assert.NotEqual<string>(first, second)
    Accounts.endAllSessions userId |> ignore
    Assert.NotEqual<string>(second, (Storage.getUserById userId).Value.SessionVersion)

[<Fact>]
let ``extreme page numbers do not overflow into first-page results`` () =
    let userId = freshUser ()
    Storage.insertExpense userId (mkDto 1m "Food" "Shop" DateTime.UtcNow) |> ignore
    let page = Storage.queryExpenses userId { Page = Int32.MaxValue; PageSize = 200; Category = None; Search = None; From = None; To = None; Currency = None; MinAmount = None; MaxAmount = None; Sort = "newest" }
    Assert.Empty(page.Items)
    Assert.Equal(1, page.Total)

[<Fact>]
let ``anomaly IDs remain stable across unchanged runs`` () =
    let userId = freshUser ()
    Storage.insertExpense userId (mkDto 10m "Other" "Night" (DateTime(2026,6,1,2,0,0))) |> ignore
    runAll userId |> ignore
    let first = (Assert.Single(Storage.getAnomalies userId)).Id
    runAll userId |> ignore
    Assert.Equal(first,(Assert.Single(Storage.getAnomalies userId)).Id)

[<Fact>]
let ``budgets and filters keep currencies separate and search wildcards literal`` () =
    let userId = freshUser ()
    Assert.True(Storage.setBudget userId "Food" "RON" 200m)
    Assert.True(Storage.setBudget userId "Food" "EUR" 50m)
    Assert.Equal(2,(Storage.getBudgets userId).Length)
    Storage.deleteBudget userId "Food" "EUR" |> ignore
    Assert.Equal("RON",(Assert.Single(Storage.getBudgets userId)).Currency)
    for currency,amount,merchant in ["RON",20m,"Discount 10%";"RON",50m,"Other";"EUR",20m,"Other"] do
        Storage.insertExpense userId { mkDto amount "Food" merchant DateTime.UtcNow with Currency=currency } |> ignore
    let query = { Page=1; PageSize=10; Category=None; Search=None; From=None; To=None; Currency=Some "RON"; MinAmount=Some 25m; MaxAmount=None; Sort="amount-desc" }
    Assert.Equal(50m,(Assert.Single((Storage.queryExpenses userId query).Items)).Amount)
    let search = { query with Currency=None; MinAmount=None; Search=Some "%" }
    Assert.Equal("Discount 10%",(Assert.Single((Storage.queryExpenses userId search).Items)).Merchant)

[<Fact>]
let ``legacy budgets migrate to dominant currency without losing limits`` () =
    let original = Storage.connectionString
    let legacyPath = Path.Combine(Path.GetTempPath(), sprintf "finance-legacy-%O.db" (Guid.NewGuid()))
    try
        use connection = new Microsoft.Data.Sqlite.SqliteConnection(sprintf "Data Source=%s" legacyPath)
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- """
            CREATE TABLE Users(Id INTEGER PRIMARY KEY, Username TEXT, PasswordHash TEXT, CreatedAt DATETIME);
            INSERT INTO Users VALUES(1,'legacy','hash','2026-01-01');
            CREATE TABLE Budgets(UserId INTEGER,Category TEXT,LimitAmount DECIMAL,PRIMARY KEY(UserId,Category));
            INSERT INTO Budgets VALUES(1,'Food',150);
        """
        command.ExecuteNonQuery() |> ignore
        Storage.configure legacyPath
        Storage.initDb()
        let budget = Assert.Single(Storage.getBudgets 1)
        Assert.Equal(150m,budget.LimitAmount)
        Assert.Equal("USD",budget.Currency)
        Assert.False(String.IsNullOrEmpty (Storage.getUserById 1).Value.SessionVersion)
        Storage.initDb() // migration is idempotent
        Assert.Single(Storage.getBudgets 1) |> ignore
    finally
        Storage.connectionString <- original
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
        File.Delete(legacyPath)

[<Fact>]
let ``demo seeding is atomic and refuses a second import`` () =
    let userId = freshUser ()
    let expenses = DemoData.generate userId DateTime.UtcNow
    Assert.Equal(Some expenses.Length,Storage.seedDemo userId expenses DemoData.budgets)
    Assert.Equal(None,Storage.seedDemo userId expenses DemoData.budgets)
    Assert.Equal(expenses.Length,(Storage.getExpenseHistory userId).Length)
    Assert.Equal(DemoData.budgets.Length,(Storage.getBudgets userId).Length)

[<Fact>]
let ``reports count all alerts beyond the API display cap`` () =
    let userId = freshUser ()
    let expenses = [1..120] |> List.map(fun day -> mkDto 10m "Other" (sprintf "Night%d" day) (DateTime(2026,6,1,2,0,0)))
    Storage.insertExpenses userId expenses |> ignore
    runAll userId |> ignore
    Assert.Equal(100,(Storage.getAnomalies userId).Length)
    Assert.Equal(120,(Stats.getDashboardStats userId None).AnomalyCount)
    Assert.Equal(120,(Stats.getMonthlyReport userId "2026-06" None).AnomalyCount)

[<Fact>]
let ``CSharp snapshots are tenant isolated encrypted and never create expenses`` () =
    let alice = freshUser ()
    let bob = freshUser ()
    let now = DateTime.UtcNow
    let source : PlannedSubscription = { SourceId=Guid.NewGuid().ToString("D"); Name="Cloud plan"; Cost=120m; Currency="EUR"; BillingPeriod="Yearly"; NextBillingDate=now.Date.AddDays(1.0); Category="Services"; IsActive=true; UpdatedAt=now }
    let snapshot : CSharpSnapshot = { SchemaVersion=1; GeneratedAt=now; TokenExpiresAt=now.AddDays(30.0); Subscriptions=[source] }
    let provider = Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()
    let protector = (provider :> Microsoft.AspNetCore.DataProtection.IDataProtectionProvider).CreateProtector("Finance.CSharpConnector.v1").CreateProtector("user:" + string alice)
    let raw = "fin_"+String.replicate 43 "a"
    let cipher = Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.Protect(protector,raw)
    Storage.saveCSharpSnapshot alice cipher snapshot now
    Assert.NotEqual<string>(raw,(Storage.getCSharpConnection alice).Value.TokenCiphertext)
    Assert.Equal(raw,Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.Unprotect(protector,(Storage.getCSharpConnection alice).Value.TokenCiphertext))
    let wrongOwnerProtector = (provider :> Microsoft.AspNetCore.DataProtection.IDataProtectionProvider).CreateProtector("Finance.CSharpConnector.v1").CreateProtector("user:" + string bob)
    Assert.Throws<System.Security.Cryptography.CryptographicException>(fun () -> Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.Unprotect(wrongOwnerProtector,cipher) |> ignore) |> ignore
    Assert.Single(Storage.getPlannedSubscriptions alice) |> ignore
    Assert.Empty(Storage.getPlannedSubscriptions bob)
    Assert.Empty(Storage.getExpenseHistory alice)
    Assert.True((Storage.getCSharpConnection bob).IsNone)
    Storage.saveCSharpSnapshot alice cipher { snapshot with Subscriptions=[{ source with Cost=150m }] } now
    Assert.Single(Storage.getIntegrationPriceAlerts alice) |> ignore
    Assert.Empty(Storage.getIntegrationPriceAlerts bob)
    Storage.markCSharpSyncFailure alice "token-rejected" now
    Assert.Equal(150m,(Assert.Single(Storage.getPlannedSubscriptions alice)).Cost)
    Assert.Equal("token-rejected",(Storage.getCSharpConnection alice).Value.Status)
    Assert.False(Storage.dismissIntegrationPriceAlert bob source.SourceId)
    Storage.saveCSharpSnapshot alice cipher { snapshot with Subscriptions=[{ source with Cost=100m }] } now
    Assert.Empty(Storage.getIntegrationPriceAlerts alice) // a decrease clears a no-longer-current increase
    Storage.disconnectCSharp alice
    Assert.Empty(Storage.getPlannedSubscriptions alice)
    Assert.Empty(Storage.getIntegrationPriceAlerts alice)
    Assert.True((Storage.getCSharpConnection alice).IsNone)

let private withQuota limit test =
    let previous = Storage.maxExpensesPerUser
    Storage.maxExpensesPerUser <- limit
    try test () finally Storage.maxExpensesPerUser <- previous

let private many n = [ for i in 1 .. n -> mkDto (decimal i) "Food" (sprintf "M%d" i) (DateTime(2026, 6, 1).AddDays(float i)) ]

[<Fact>]
let ``an account stops at its quota and other accounts continue`` () =
    withQuota 5 (fun () ->
        let full, other = freshUser (), freshUser ()
        Assert.Equal(Ok 5, Storage.insertExpenses full (many 5))
        Assert.True(Result.isError (Storage.insertExpense full (List.head (many 1))))
        Assert.True(Result.isOk (Storage.insertExpense other (List.head (many 1)))))

[<Fact>]
let ``a batch that does not fit adds nothing`` () =
    withQuota 5 (fun () ->
        let user = freshUser ()
        Assert.True(Result.isError (Storage.insertExpenses user (many 6)))
        Assert.Empty(Storage.getExpenseHistory user))

[<Fact>]
let ``concurrent inserts share one quota`` () =
    withQuota 10 (fun () ->
        let user = freshUser ()
        let results = Array.Parallel.init 30 (fun _ -> Storage.insertExpense user (List.head (many 1)))
        Assert.Equal(10, results |> Array.filter Result.isOk |> Array.length)
        Assert.Equal(10, (Storage.getExpenseHistory user).Length))

[<Fact>]
let ``an account above a lowered quota keeps its rows and can still edit and delete`` () =
    let user = freshUser ()
    Storage.insertExpenses user (many 8) |> ignore
    withQuota 5 (fun () ->
        let rows = Storage.getExpenseHistory user
        Assert.Equal(8, rows.Length)
        Assert.True(Storage.updateExpense user rows.Head.Id (mkDto 1m "Food" "Edited" (DateTime(2026, 6, 1))))
        Assert.True(Storage.deleteExpense user rows.Head.Id))

[<Fact>]
let ``an import that exceeds the quota adds nothing and stays available`` () =
    withQuota 2 (fun () ->
        let user = freshUser ()
        let preview = previewImport user (many 3)
        match ImportWorkflow.commit user preview.batch.id true with
        | Error (409, _) -> ()
        | other -> failwithf "Unexpected result %A" other
        Assert.Empty(Storage.getExpenseHistory user)
        Assert.True(Result.isOk (ImportWorkflow.getPreview user preview.batch.id)))

[<Fact>]
let ``budgets are bounded and existing ones can still change`` () =
    let user = freshUser ()
    for i in 1 .. Storage.MaxBudgetsPerUser do
        Assert.True(Storage.setBudget user (sprintf "C%d" i) "RON" 10m)
    Assert.False(Storage.setBudget user "One more" "RON" 10m)
    Assert.True(Storage.setBudget user "C1" "RON" 20m)
    Assert.Equal(Storage.MaxBudgetsPerUser, (Storage.getBudgets user).Length)

[<Fact>]
let ``a repeated detection run keeps the stored findings unchanged`` () =
    let user = freshUser ()
    for hour in 1 .. 3 do
        Storage.insertExpense user (mkDto 10m "Food" "KFC" (DateTime(2026, 6, hour, hour, 0, 0))) |> ignore
    Assert.Equal(3, runAll user)
    let first = Storage.getAnomalies user
    Assert.Equal(3, runAll user)
    Assert.Equal<Anomaly list>(first, Storage.getAnomalies user)
    Assert.Equal(3, (Storage.getOpenAnomalyExpenseIds user).Length)

// ---- the whole account ----

[<Fact>]
let ``every table with account data is covered by export and deletion`` () =
    initDb.Force()
    use conn = new SqliteConnection(Storage.connectionString)
    let tables =
        conn.Query<string>("SELECT m.name FROM sqlite_master m JOIN pragma_table_info(m.name) c ON c.name='UserId' WHERE m.type='table'") |> Set.ofSeq
    Assert.Equal<Set<string>>(tables, Set.ofList Storage.accountTables)

[<Fact>]
let ``Romanian sample data has every text translated and gives the same findings`` () =
    let english, romanian = freshUser (), freshUser ()
    Assert.Equal(DemoData.load english, DemoData.loadIn true romanian)
    let used user = Storage.getExpenseHistory user |> List.map (fun e -> e.Category, e.Currency) |> Set.ofList
    Assert.Empty(Set.intersect (Set.map fst (used english)) (Set.map fst (used romanian)) |> Set.remove "Transport")
    Assert.Equal<Set<string>>(set [ "RON"; "EUR" ], used romanian |> Set.map snd)
    Assert.All(Storage.getBudgets romanian, fun b -> Assert.True(b.Currency = "RON" && Set.contains (b.Category, "RON") (used romanian)))
    runAll english |> ignore
    runAll romanian |> ignore
    let rules user = Storage.getAnomalyViews user false |> List.map (fun a -> a.RuleCode) |> Set.ofList
    // The amounts vary a little with the account, so only the kinds of finding are the same.
    Assert.Equal<Set<string>>(rules english, rules romanian)

let private filledUser () =
    let user = freshUser ()
    DemoData.load user |> ignore
    runAll user |> ignore
    Storage.muteFromAnomaly user (Storage.getAnomalyViews user false).Head.Id |> ignore
    Planning.addRule user { Pattern="Lidl"; MatchKind="contains"; Category="Groceries" } |> ignore
    Accounts.newRecoveryCodes user |> ignore
    Accounts.startSession user false "Firefox" "192.0.2.*" DateTime.UtcNow |> ignore
    previewImport user [ mkDto 10m "Food" "Shop" (DateTime(2026,11,3)) ] |> ignore
    user

let private rowsOf user =
    use conn = new SqliteConnection(Storage.connectionString)
    Storage.accountTables |> List.sumBy (fun t -> conn.QuerySingle<int>(sprintf "SELECT COUNT(*) FROM %s WHERE UserId=@U" t, {| U=user |}))

[<Fact>]
let ``deleting an account removes every row and nobody else's`` () =
    let gone, stays = filledUser (), filledUser ()
    let before = rowsOf stays
    Storage.deleteAccount gone
    Assert.Equal(0, rowsOf gone)
    Assert.True((Storage.getUserById gone).IsNone)
    Assert.Equal(before, rowsOf stays)

[<Fact>]
let ``clearing records keeps the account usable`` () =
    let user = filledUser ()
    Storage.clearRecords user
    Assert.True((Storage.getUserById user).IsSome)
    Assert.Equal(Accounts.RecoveryCodeCount, Accounts.recoveryCodesLeft user)
    Assert.Empty(Storage.getExpenseHistory user)
    Assert.Empty(Planning.goals user DateTime.UtcNow)
    Assert.True((DemoData.load user).IsSome)

[<Fact>]
let ``the export is complete and holds no secrets`` () =
    let user = filledUser ()
    Accounts.savePendingTotp user "pending-secret"
    use stream = new MemoryStream()
    (Accounts.export user stream).Wait()
    let text = Text.Encoding.UTF8.GetString(stream.ToArray())
    use document = Text.Json.JsonDocument.Parse text
    Assert.Equal((Storage.getExpenseHistory user).Length, document.RootElement.GetProperty("expenses").GetArrayLength())
    Assert.Equal(2, document.RootElement.GetProperty("goals").GetArrayLength())
    let session = (Accounts.sessions user DateTime.UtcNow).Head
    for secret in [ session.Id; "pending-secret"; "passwordHash"; "codeHash"; "tokenCiphertext" ] do
        Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase)

[<Fact>]
let ``recovery codes work once in any notation`` () =
    let user = freshUser ()
    let codes = Accounts.newRecoveryCodes user
    Assert.Equal(Accounts.RecoveryCodeCount, (List.distinct codes).Length)
    let typed = codes.Head.ToLowerInvariant().Replace("-", " ")
    Assert.True(Accounts.useRecoveryCode user typed)
    Assert.False(Accounts.useRecoveryCode user typed)
    Assert.False(Accounts.useRecoveryCode user "")
    Assert.False(Accounts.useRecoveryCode (freshUser ()) codes[1])
    Accounts.newRecoveryCodes user |> ignore
    Assert.False(Accounts.useRecoveryCode user codes[1])

[<Fact>]
let ``a one-time code step cannot be replayed`` () =
    let user = freshUser ()
    Accounts.savePendingTotp user "secret"
    Assert.False(Accounts.enableTotp user "another" 10L)
    Assert.True(Accounts.enableTotp user "secret" 10L)
    Assert.False(Accounts.useTotpStep user 10L)
    Assert.True(Accounts.useTotpStep user 11L)
    Assert.False(Accounts.useTotpStep user 9L)

[<Fact>]
let ``guests expire with their data and can become accounts`` () =
    initDb.Force()
    let now = DateTime.UtcNow
    let expired = (Accounts.createGuest (now.AddHours -25.0)).Value
    let kept = (Accounts.createGuest (now.AddHours -25.0)).Value
    let active = (Accounts.createGuest now).Value
    DemoData.load expired.Id |> ignore
    let taken = (Storage.getUserById (freshUser ())).Value.Username
    Assert.False(Accounts.claimGuest kept.Id (taken.ToUpperInvariant()) "hash")
    Assert.True(Accounts.claimGuest kept.Id (sprintf "claimed_%d" kept.Id) "hash")
    Assert.False(Accounts.claimGuest kept.Id "again" "hash")
    Assert.Equal(None, Storage.findForSignIn active.Username |> Option.map (fun u -> u.Id))
    Accounts.removeExpiredGuests now
    Assert.True((Storage.getUserById expired.Id).IsNone)
    Assert.Equal(0, rowsOf expired.Id)
    Assert.True((Storage.getUserById kept.Id).IsSome && (Storage.getUserById active.Id).IsSome)

[<Fact>]
let ``goals never go below zero and belong to one account`` () =
    let user, other = freshUser (), freshUser ()
    let id = (Planning.addGoal user { Name="Trip"; TargetAmount=100m; Currency="EUR"; Deadline=Nullable() }).Value
    let add owner amount = Planning.addGoalEntry owner id { Amount=amount; Note=null; Date=DateTime(2026,11,3) }
    Assert.Equal(Ok (), add user 0.30m)
    Assert.True(match add user -0.31m with Error (409, _) -> true | _ -> false)
    Assert.Equal(Ok (), add user -0.30m)
    Assert.True(match add other 5m with Error (404, _) -> true | _ -> false)
    Assert.False(Planning.deleteGoal other id)
    Assert.True(Planning.deleteGoal user id)
    Assert.Empty(Planning.goals user DateTime.UtcNow)

[<Fact>]
let ``applying a rule respects more specific rules and other accounts`` () =
    let user, other = freshUser (), freshUser ()
    for owner in [ user; other ] do
        for merchant in [ "Uber Trip"; "Uber Eats"; "Shop" ] do
            Storage.insertExpense owner (mkDto 10m "Misc" merchant (DateTime(2026,11,3))) |> ok |> ignore
    let broad = (Planning.addRule user { Pattern="uber"; MatchKind="contains"; Category="Transport" }).Value
    Planning.addRule user { Pattern="uber eats"; MatchKind="exact"; Category="Eating out" } |> ignore
    Assert.Equal(Some 1, Planning.applyRule user broad.Id false)
    Assert.Equal(Some 1, Planning.applyRule user broad.Id true)
    Assert.Equal(Some 0, Planning.applyRule user broad.Id true)
    Assert.Equal(None, Planning.applyRule other broad.Id true)
    let category merchant = (Storage.getExpenseHistory user |> List.find (fun e -> e.Merchant = merchant)).Category
    Assert.Equal(("Transport", "Misc", "Misc"), (category "Uber Trip", category "Uber Eats", category "Shop"))
    Assert.All(Storage.getExpenseHistory other, fun e -> Assert.Equal("Misc", e.Category))
    Planning.addRule user { Pattern="UBER EATS"; MatchKind="exact"; Category="Delivery" } |> ignore
    Assert.Equal(2, (Planning.rules user).Length)
    let preview = previewImport user [ mkDto 3m "Misc" "UBER EATS" (DateTime(2026,11,4)) ]
    Assert.Contains("Delivery", Text.Json.JsonSerializer.Serialize preview)

[<Fact>]
let ``bulk changes and renames stay inside the account`` () =
    let user, other = freshUser (), freshUser ()
    let add owner category = (Storage.insertExpense owner (mkDto 10m category "Shop" (DateTime(2026,11,3))) |> ok).Id
    let a, b, foreign = add user "Food", add user "Food", add other "Food"
    Assert.Equal(1, Storage.bulkCategorize user [ a; foreign ] "Fun")
    Assert.Equal(1, Storage.bulkDelete user [ b; foreign ])
    Assert.Equal("Food", (Storage.getExpenseById other foreign).Value.Category)
    Storage.setBudget user "Fun" "USD" 10m |> ignore
    Storage.setBudget user "Leisure" "USD" 20m |> ignore
    Assert.Equal(1, Storage.renameCategory user "Fun" "Leisure")
    let budget = Assert.Single(Storage.getBudgets user)
    Assert.Equal(("Leisure", 20m), (budget.Category, budget.LimitAmount))
    Assert.Equal(1, Storage.renameCategory user "Leisure" "Leisure")
    Assert.Single(Storage.getBudgets user) |> ignore

[<Fact>]
let ``muted rules, reopened findings and own settings survive a new run`` () =
    let user = freshUser ()
    DemoData.load user |> ignore
    runAll user |> ignore
    let findings = Storage.getAnomalyViews user false
    let night = findings |> List.find (fun a -> a.RuleCode = "NIGHT")
    Assert.True(Storage.muteFromAnomaly user night.Id)
    runAll user |> ignore
    Assert.DoesNotContain(Storage.getAnomalyViews user false, fun a -> a.RuleCode = "NIGHT")
    Assert.True(Storage.deleteMute user (Assert.Single(Storage.getMutes user)).Id)
    runAll user |> ignore
    let again = Storage.getAnomalyViews user false |> List.find (fun a -> a.RuleCode = "NIGHT")
    Assert.True(Storage.resolveAnomaly user again.Id)
    Assert.True((Assert.Single(Storage.getAnomalyViews user true)).ResolvedAt.HasValue)
    Assert.True(Storage.reopenAnomaly user again.Id)
    Assert.False(Storage.reopenAnomaly (freshUser ()) again.Id)
    AnomalyEngine.saveSettings user { AnomalyRules.defaults with DisabledRules=[ "NIGHT" ] }
    runAll user |> ignore
    Assert.DoesNotContain(Storage.getAnomalyViews user false, fun a -> a.RuleCode = "NIGHT")
    Storage.savePreferences user { Storage.getPreferences user with DetectionJson="{broken" }
    Assert.Equal(AnomalyRules.defaults, AnomalyEngine.settingsOf user)
