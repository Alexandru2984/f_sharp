namespace FinanceAnomalyDetector

open System
open Microsoft.Data.Sqlite
open Dapper

/// SQLite has no native decimal type: whole amounts come back as Int64 and
/// fractional ones as Double, either of which breaks Dapper's default strict
/// cast to decimal. This handler accepts whatever affinity SQLite chose.
type private SqliteDecimalHandler() =
    inherit SqlMapper.TypeHandler<decimal>()
    override _.SetValue(param, value) = param.Value <- value
    override _.Parse(value: obj) =
        match value with
        | :? decimal as d -> d
        | :? double as d -> decimal d
        | :? int64 as i -> decimal i
        | :? string as s -> Convert.ToDecimal(s, System.Globalization.CultureInfo.InvariantCulture)
        | other -> Convert.ToDecimal(other, System.Globalization.CultureInfo.InvariantCulture)

module Storage =
    do SqlMapper.AddTypeHandler(SqliteDecimalHandler())

    /// Set at startup via configure(); tests point this at a throwaway file.
    let mutable connectionString = "Data Source=data/finance.db;Foreign Keys=True"

    let configure (dbPath: string) =
        let dir = System.IO.Path.GetDirectoryName(dbPath: string)
        if not (String.IsNullOrEmpty dir) then
            System.IO.Directory.CreateDirectory(dir) |> ignore
        let options = SqliteConnectionStringBuilder()
        options.DataSource <- dbPath
        options.ForeignKeys <- Nullable true
        options.DefaultTimeout <- 15
        connectionString <- options.ToString()

    let private columnExists (conn: SqliteConnection) (table: string) (column: string) =
        conn.Query<string>(sprintf "SELECT name FROM pragma_table_info('%s')" table)
        |> Seq.exists (fun c -> String.Equals(c, column, StringComparison.OrdinalIgnoreCase))

    let initDb () =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        let cmd = conn.CreateCommand()
        cmd.CommandText <- """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS Users (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Username TEXT UNIQUE NOT NULL,
                PasswordHash TEXT NOT NULL,
                CreatedAt DATETIME NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Expenses (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId INTEGER NOT NULL,
                Amount DECIMAL NOT NULL,
                Currency TEXT NOT NULL,
                Category TEXT NOT NULL,
                Merchant TEXT NOT NULL,
                Description TEXT,
                Date DATETIME NOT NULL,
                CreatedAt DATETIME NOT NULL,
                FOREIGN KEY(UserId) REFERENCES Users(Id)
            );
            CREATE TABLE IF NOT EXISTS Anomalies (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId INTEGER NOT NULL,
                ExpenseId INTEGER NOT NULL,
                Score INTEGER NOT NULL,
                Severity TEXT NOT NULL,
                Reason TEXT NOT NULL,
                Recommendation TEXT NOT NULL,
                DetectedAt DATETIME NOT NULL,
                IsResolved BOOLEAN NOT NULL DEFAULT 0,
                FOREIGN KEY(UserId) REFERENCES Users(Id),
                FOREIGN KEY(ExpenseId) REFERENCES Expenses(Id)
            );
            CREATE TABLE IF NOT EXISTS Budgets (
                UserId INTEGER NOT NULL,
                Category TEXT NOT NULL,
                LimitAmount DECIMAL NOT NULL,
                PRIMARY KEY(UserId, Category),
                FOREIGN KEY(UserId) REFERENCES Users(Id)
            );
            CREATE INDEX IF NOT EXISTS IX_Expenses_UserId_Date ON Expenses(UserId, Date);
            CREATE INDEX IF NOT EXISTS IX_Expenses_UserId_Category ON Expenses(UserId, Category);
            CREATE INDEX IF NOT EXISTS IX_Anomalies_UserId_Resolved ON Anomalies(UserId, IsResolved);
        """
        cmd.ExecuteNonQuery() |> ignore

        conn.Execute("""
            CREATE TABLE IF NOT EXISTS CSharpConnections(
                UserId INTEGER PRIMARY KEY REFERENCES Users(Id), TokenCiphertext TEXT NOT NULL,
                LastSyncedAt DATETIME NOT NULL, LastAttemptAt DATETIME NOT NULL,
                TokenExpiresAt DATETIME NOT NULL, Status TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS PlannedSubscriptions(
                UserId INTEGER NOT NULL REFERENCES Users(Id), SourceId TEXT NOT NULL,
                Name TEXT NOT NULL, Cost DECIMAL NOT NULL, Currency TEXT NOT NULL,
                BillingPeriod TEXT NOT NULL, NextBillingDate DATETIME NOT NULL,
                Category TEXT NOT NULL, IsActive BOOLEAN NOT NULL, UpdatedAt DATETIME NOT NULL,
                PRIMARY KEY(UserId,SourceId));
            CREATE TABLE IF NOT EXISTS IntegrationPriceAlerts(
                UserId INTEGER NOT NULL REFERENCES Users(Id), SourceId TEXT NOT NULL,
                Name TEXT NOT NULL, OldCost DECIMAL NOT NULL, NewCost DECIMAL NOT NULL,
                Currency TEXT NOT NULL, DetectedAt DATETIME NOT NULL, PRIMARY KEY(UserId,SourceId));
        """) |> ignore

        // Lightweight migration for databases created before RuleCode existed.
        if not (columnExists conn "Anomalies" "RuleCode") then
            conn.Execute("ALTER TABLE Anomalies ADD COLUMN RuleCode TEXT NOT NULL DEFAULT 'LEGACY'") |> ignore

        conn.Execute("CREATE INDEX IF NOT EXISTS IX_Anomalies_User_Expense_Rule ON Anomalies(UserId, ExpenseId, RuleCode, IsResolved)") |> ignore

        if not (columnExists conn "Users" "SessionVersion") then
            conn.Execute("ALTER TABLE Users ADD COLUMN SessionVersion TEXT NOT NULL DEFAULT ''") |> ignore
        conn.Execute("UPDATE Users SET SessionVersion = lower(hex(randomblob(32))) WHERE SessionVersion = ''") |> ignore

        conn.Execute("""
            CREATE TABLE IF NOT EXISTS ImportBatches(
                Id TEXT PRIMARY KEY, UserId INTEGER NOT NULL REFERENCES Users(Id),
                FileName TEXT NOT NULL, Status TEXT NOT NULL,
                CreatedAt DATETIME NOT NULL, ExpiresAt DATETIME NOT NULL,
                ValidRows INTEGER NOT NULL, InvalidRows INTEGER NOT NULL, IgnoredRows INTEGER NOT NULL,
                DuplicateRows INTEGER NOT NULL, ImportedRows INTEGER NOT NULL DEFAULT 0,
                SkippedDuplicates INTEGER NOT NULL DEFAULT 0, UndoDeletedRows INTEGER NOT NULL DEFAULT 0,
                UndoPreservedRows INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS IX_ImportBatches_User_Status ON ImportBatches(UserId,Status,CreatedAt);
            CREATE INDEX IF NOT EXISTS IX_ImportBatches_Expiry ON ImportBatches(Status,ExpiresAt);
            CREATE TABLE IF NOT EXISTS ImportRows(
                BatchId TEXT NOT NULL REFERENCES ImportBatches(Id) ON DELETE CASCADE,
                RowNumber INTEGER NOT NULL, ExpenseJson TEXT NOT NULL, RowStatus TEXT NOT NULL, ErrorsJson TEXT NOT NULL,
                PRIMARY KEY(BatchId,RowNumber));
        """) |> ignore
        if not (columnExists conn "Expenses" "ImportBatchId") then
            conn.Execute("ALTER TABLE Expenses ADD COLUMN ImportBatchId TEXT") |> ignore
        if not (columnExists conn "Expenses" "ImportUnedited") then
            conn.Execute("ALTER TABLE Expenses ADD COLUMN ImportUnedited INTEGER NOT NULL DEFAULT 0") |> ignore
        conn.Execute("CREATE INDEX IF NOT EXISTS IX_Expenses_ImportBatch ON Expenses(UserId,ImportBatchId)") |> ignore
        // Also protects edits made by an older binary after a release rollback.
        conn.Execute("""CREATE TRIGGER IF NOT EXISTS MarkImportedExpenseEdited
            AFTER UPDATE OF Amount,Currency,Category,Merchant,Description,Date ON Expenses
            WHEN NEW.ImportUnedited=1
            BEGIN UPDATE Expenses SET ImportUnedited=0 WHERE Id=NEW.Id; END""") |> ignore

        conn.Execute("""
            CREATE TABLE IF NOT EXISTS Sessions(
                Id TEXT PRIMARY KEY, UserId INTEGER NOT NULL REFERENCES Users(Id),
                CreatedAt DATETIME NOT NULL, LastSeenAt DATETIME NOT NULL, ExpiresAt DATETIME NOT NULL,
                IdleMinutes INTEGER NOT NULL, Client TEXT NOT NULL, Network TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_Sessions_User ON Sessions(UserId, LastSeenAt);
            CREATE TABLE IF NOT EXISTS SecurityEvents(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL REFERENCES Users(Id),
                Kind TEXT NOT NULL, At DATETIME NOT NULL, Times INTEGER NOT NULL,
                Client TEXT NOT NULL, Network TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_SecurityEvents_User ON SecurityEvents(UserId, Id);
            CREATE TABLE IF NOT EXISTS RecoveryCodes(
                UserId INTEGER NOT NULL REFERENCES Users(Id), CodeHash TEXT NOT NULL, PRIMARY KEY(UserId, CodeHash));
            CREATE TABLE IF NOT EXISTS Passkeys(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
                CredentialId BLOB NOT NULL UNIQUE, PublicKey BLOB NOT NULL, Name TEXT NOT NULL,
                SignCount INTEGER NOT NULL, Transports TEXT NOT NULL, BackupEligible INTEGER NOT NULL, BackedUp INTEGER NOT NULL,
                CreatedAt DATETIME NOT NULL, LastUsedAt DATETIME);
            CREATE INDEX IF NOT EXISTS IX_Passkeys_User ON Passkeys(UserId);
            CREATE TABLE IF NOT EXISTS Preferences(
                UserId INTEGER PRIMARY KEY REFERENCES Users(Id), TimeZone TEXT NOT NULL DEFAULT '',
                Currency TEXT NOT NULL DEFAULT '', DetectionJson TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS AnomalyMutes(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL REFERENCES Users(Id),
                RuleCode TEXT NOT NULL, Merchant TEXT NOT NULL, UNIQUE(UserId, RuleCode, Merchant));
            CREATE TABLE IF NOT EXISTS Incomes(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL REFERENCES Users(Id),
                Amount DECIMAL NOT NULL, Currency TEXT NOT NULL, Source TEXT NOT NULL, Note TEXT NOT NULL, Date DATETIME NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_Incomes_User_Date ON Incomes(UserId, Date);
            CREATE TABLE IF NOT EXISTS Goals(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL REFERENCES Users(Id),
                Name TEXT NOT NULL, TargetAmount DECIMAL NOT NULL, Currency TEXT NOT NULL,
                Deadline DATETIME, CreatedAt DATETIME NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_Goals_User ON Goals(UserId);
            CREATE TABLE IF NOT EXISTS GoalEntries(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, GoalId INTEGER NOT NULL REFERENCES Goals(Id) ON DELETE CASCADE,
                UserId INTEGER NOT NULL REFERENCES Users(Id), Amount DECIMAL NOT NULL, Note TEXT NOT NULL, Date DATETIME NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_GoalEntries_Goal ON GoalEntries(GoalId);
            CREATE TABLE IF NOT EXISTS CategoryRules(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL REFERENCES Users(Id),
                Pattern TEXT NOT NULL, MatchKind TEXT NOT NULL, Category TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_CategoryRules_User ON CategoryRules(UserId);
            CREATE TABLE IF NOT EXISTS ImportProfiles(
                UserId INTEGER NOT NULL REFERENCES Users(Id), Signature TEXT NOT NULL,
                OptionsJson TEXT NOT NULL, UpdatedAt DATETIME NOT NULL, PRIMARY KEY(UserId, Signature));
        """) |> ignore
        for table, column, definition in
            [ "Users", "IsGuest", "INTEGER NOT NULL DEFAULT 0"; "Users", "ExpiresAt", "DATETIME"
              "Users", "TotpSecret", "TEXT"; "Users", "TotpPending", "TEXT"; "Users", "TotpLastStep", "INTEGER NOT NULL DEFAULT 0"
              "Anomalies", "Typical", "DECIMAL"; "Anomalies", "ResolvedAt", "DATETIME" ] do
            if not (columnExists conn table column) then
                conn.Execute(sprintf "ALTER TABLE %s ADD COLUMN %s %s" table column definition) |> ignore

        // Preserve each legacy budget in the account's dominant currency once.
        if not (columnExists conn "Budgets" "Currency") then
            use tx = conn.BeginTransaction()
            conn.Execute("""
                CREATE TABLE BudgetsV2 (
                    UserId INTEGER NOT NULL REFERENCES Users(Id), Category TEXT NOT NULL,
                    Currency TEXT NOT NULL, LimitAmount DECIMAL NOT NULL,
                    PRIMARY KEY(UserId, Category, Currency));
                INSERT INTO BudgetsV2
                    SELECT b.UserId, b.Category, COALESCE((SELECT e.Currency FROM Expenses e
                        WHERE e.UserId=b.UserId GROUP BY e.Currency ORDER BY COUNT(*) DESC, e.Currency LIMIT 1), 'USD'), b.LimitAmount
                    FROM Budgets b;
                DROP TABLE Budgets;
                ALTER TABLE BudgetsV2 RENAME TO Budgets;
            """, transaction = tx) |> ignore
            tx.Commit()

    /// Every table with account data, in an order that respects references.
    let accountTables =
        [ "Anomalies"; "AnomalyMutes"; "GoalEntries"; "Goals"; "Incomes"; "CategoryRules"; "ImportProfiles"; "ImportBatches"
          "Expenses"; "Budgets"; "IntegrationPriceAlerts"; "PlannedSubscriptions"; "CSharpConnections"; "Preferences"
          "RecoveryCodes"; "Passkeys"; "SecurityEvents"; "Sessions" ]

    /// Kept when an account is emptied but not closed.
    let private credentialTables = set [ "Preferences"; "RecoveryCodes"; "Passkeys"; "SecurityEvents"; "Sessions" ]

    let private eraseTables userId tables closeAccount =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        // Freed pages are overwritten, so erased records do not linger in the file.
        conn.Execute("PRAGMA secure_delete=ON") |> ignore
        use tx = conn.BeginTransaction()
        for table in tables do
            conn.Execute(sprintf "DELETE FROM %s WHERE UserId=@UserId" table, {| UserId=userId |}, tx) |> ignore
        if closeAccount then conn.Execute("DELETE FROM Users WHERE Id=@UserId", {| UserId=userId |}, tx) |> ignore
        tx.Commit()

    let deleteAccount userId = eraseTables userId accountTables true
    let clearRecords userId = eraseTables userId (accountTables |> List.filter (credentialTables.Contains >> not)) false

    let getPreferences userId : Preferences =
        use conn = new SqliteConnection(connectionString)
        conn.Query<Preferences>("SELECT TimeZone,Currency,DetectionJson FROM Preferences WHERE UserId=@UserId", {| UserId=userId |})
        |> Seq.tryHead |> Option.defaultValue { TimeZone=""; Currency=""; DetectionJson="" }

    let savePreferences userId (preferences: Preferences) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("""INSERT INTO Preferences(UserId,TimeZone,Currency,DetectionJson) VALUES(@UserId,@TimeZone,@Currency,@DetectionJson)
            ON CONFLICT(UserId) DO UPDATE SET TimeZone=excluded.TimeZone,Currency=excluded.Currency,DetectionJson=excluded.DetectionJson""",
            {| UserId=userId; TimeZone=preferences.TimeZone; Currency=preferences.Currency; DetectionJson=preferences.DetectionJson |}) |> ignore

    /// Rows one account may hold. Existing rows stay available when the limit is lowered.
    let mutable maxExpensesPerUser = 50000

    [<Literal>]
    let MaxBudgetsPerUser = 500

    /// Ceiling for the whole database file, so that many accounts together
    /// cannot fill the disk that other services and the backups share.
    let mutable maxDatabaseBytes = 4096L * 1024L * 1024L

    let storageIsFull (conn: SqliteConnection) (tx: SqliteTransaction) =
        let value pragma = conn.QuerySingle<int64>("PRAGMA " + pragma, transaction = tx)
        (value "page_count" - value "freelist_count") * value "page_size" >= maxDatabaseBytes

    /// The reason why `adding` more rows do not fit, or None. Transactions take
    /// the write lock first, so concurrent requests cannot share one allowance.
    let quotaError (conn: SqliteConnection) (tx: SqliteTransaction) userId adding =
        if storageIsFull conn tx then Some "The service has reached its storage limit. Nothing was added; existing records stay available."
        else
        let held = conn.QuerySingle<int>("SELECT COUNT(*) FROM Expenses WHERE UserId=@UserId", {| UserId = userId |}, tx)
        let guest = conn.QuerySingle<int>("SELECT COUNT(*) FROM Users WHERE Id=@UserId AND IsGuest=1", {| UserId = userId |}, tx) > 0
        let limit = if guest then min 2000 maxExpensesPerUser else maxExpensesPerUser
        if held + adding <= limit then None
        else Some (sprintf "This account holds %d of at most %d expenses, so %d more do not fit. Nothing was added." held limit adding)

    let private insertExpenseSql = """
        INSERT INTO Expenses (UserId, Amount, Currency, Category, Merchant, Description, Date, CreatedAt)
        VALUES (@UserId, @Amount, @Currency, @Category, @Merchant, @Description, @Date, @CreatedAt);
        SELECT last_insert_rowid();
    """

    let insertExpense userId (expense: ExpenseDto) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        match quotaError conn tx userId 1 with
        | Some message -> Error message
        | None ->
            let now = DateTime.UtcNow
            let id = conn.QuerySingle<int>(insertExpenseSql, {| UserId = userId; Amount = expense.Amount; Currency = expense.Currency; Category = expense.Category; Merchant = expense.Merchant; Description = expense.Description; Date = expense.Date; CreatedAt = now |}, tx)
            tx.Commit()
            Ok { Id = id
                 UserId = userId
                 Amount = expense.Amount
                 Currency = expense.Currency
                 Category = expense.Category
                 Merchant = expense.Merchant
                 Description = expense.Description
                 Date = expense.Date
                 CreatedAt = now }

    /// Inserts a whole batch or nothing; returns the row count.
    let insertExpenses userId (expenses: ExpenseDto list) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        match quotaError conn tx userId expenses.Length with
        | Some message -> Error message
        | None ->
            let now = DateTime.UtcNow
            for e in expenses do
                conn.Execute(insertExpenseSql, {| UserId = userId; Amount = e.Amount; Currency = e.Currency; Category = e.Category; Merchant = e.Merchant; Description = e.Description; Date = e.Date; CreatedAt = now |}, tx) |> ignore
            tx.Commit()
            Ok expenses.Length

    /// The empty-account check and seed share one write transaction.
    let seedDemo userId (expenses: ExpenseDto list) (budgets: (string * decimal) list) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        let exists = conn.QuerySingle<int>("SELECT EXISTS(SELECT 1 FROM Expenses WHERE UserId=@UserId)", {| UserId = userId |}, tx) <> 0
        if exists then None
        else
            let now = DateTime.UtcNow
            for e in expenses do
                conn.Execute(insertExpenseSql, {| UserId=userId; Amount=e.Amount; Currency=e.Currency; Category=e.Category; Merchant=e.Merchant; Description=e.Description; Date=e.Date; CreatedAt=now |}, tx) |> ignore
            for category, limit in budgets do
                conn.Execute("INSERT OR IGNORE INTO Budgets(UserId,Category,Currency,LimitAmount) VALUES(@UserId,@Category,@Currency,@Limit)", {| UserId=userId; Category=category; Currency=expenses.Head.Currency; Limit=limit |}, tx) |> ignore
            tx.Commit()
            Some expenses.Length

    /// The user's full history for analytics, without descriptions. Rows are read
    /// one by one and repeated names are shared, so a full account costs a few
    /// megabytes instead of a copy of every text.
    let getExpenseHistory userId =
        use conn = new SqliteConnection(connectionString)
        let names = System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal)
        let shared (name: string) =
            match names.TryGetValue name with
            | true, known -> known
            | _ -> names.Add(name, name); name
        conn.Query<Expense>("SELECT Id, UserId, Amount, Currency, Category, Merchant, '' AS Description, Date, CreatedAt FROM Expenses WHERE UserId = @UserId", {| UserId = userId |}, buffered = false)
        |> Seq.map (fun e -> { e with Currency = shared e.Currency; Category = shared e.Category; Merchant = shared e.Merchant })
        |> List.ofSeq

    let getExpenseById userId (id: int) =
        use conn = new SqliteConnection(connectionString)
        conn.Query<Expense>("SELECT * FROM Expenses WHERE UserId = @UserId AND Id = @Id", {| UserId = userId; Id = id |}) |> Seq.tryHead

    /// Paginated, filtered expense listing. Filters are combined with AND;
    /// search matches merchant or description as a substring.
    let private expenseFilter userId (query: ExpenseQuery) =
        let conditions = System.Text.StringBuilder("WHERE UserId = @UserId")
        let parameters = DynamicParameters()
        parameters.Add("UserId", userId)
        query.Category |> Option.iter (fun c ->
            conditions.Append(" AND Category = @Category") |> ignore
            parameters.Add("Category", c))
        query.Search |> Option.iter (fun s ->
            conditions.Append(" AND (Merchant LIKE @Search ESCAPE '\\' OR Description LIKE @Search ESCAPE '\\')") |> ignore
            parameters.Add("Search", "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"))
        query.From |> Option.iter (fun f ->
            conditions.Append(" AND Date >= @From") |> ignore
            parameters.Add("From", f))
        query.To |> Option.iter (fun t ->
            conditions.Append(" AND Date < @To") |> ignore
            parameters.Add("To", t))
        query.Currency |> Option.iter (fun c ->
            conditions.Append(" AND Currency = @Currency") |> ignore
            parameters.Add("Currency", c))
        query.MinAmount |> Option.iter (fun n ->
            conditions.Append(" AND CAST(Amount AS NUMERIC) >= @MinAmount") |> ignore
            parameters.Add("MinAmount", n))
        query.MaxAmount |> Option.iter (fun n ->
            conditions.Append(" AND CAST(Amount AS NUMERIC) <= @MaxAmount") |> ignore
            parameters.Add("MaxAmount", n))
        conditions.ToString(), parameters

    let private expenseOrder sort =
        match sort with
        | "oldest" -> "Date ASC, Id ASC"
        | "amount-desc" -> "CAST(Amount AS NUMERIC) DESC, Id DESC"
        | "amount-asc" -> "CAST(Amount AS NUMERIC) ASC, Id DESC"
        | _ -> "Date DESC, Id DESC"

    /// Reads the matching rows one by one, for exports of any size.
    let streamFilteredExpenses userId (query: ExpenseQuery) = seq {
        use conn = new SqliteConnection(connectionString)
        let whereClause, parameters = expenseFilter userId query
        yield! conn.Query<Expense>(sprintf "SELECT * FROM Expenses %s ORDER BY %s" whereClause (expenseOrder query.Sort), parameters, buffered = false)
    }

    let queryExpenses userId (query: ExpenseQuery) =
        use conn = new SqliteConnection(connectionString)
        let whereClause, parameters = expenseFilter userId query
        let total = conn.QuerySingle<int>(sprintf "SELECT COUNT(*) FROM Expenses %s" whereClause, parameters)
        parameters.Add("Limit", query.PageSize)
        parameters.Add("Offset", (int64 query.Page - 1L) * int64 query.PageSize)
        let items =
            conn.Query<Expense>(
                sprintf "SELECT * FROM Expenses %s ORDER BY %s LIMIT @Limit OFFSET @Offset" whereClause (expenseOrder query.Sort),
                parameters)
            |> List.ofSeq
        { Items = items; Total = total; Page = query.Page; PageSize = query.PageSize }

    let updateExpense userId (id: int) (expense: ExpenseDto) =
        use conn = new SqliteConnection(connectionString)
        let sql = """
            UPDATE Expenses
            SET Amount = @Amount, Currency = @Currency, Category = @Category,
                Merchant = @Merchant, Description = @Description, Date = @Date, ImportUnedited = 0
            WHERE Id = @Id AND UserId = @UserId
        """
        conn.Execute(sql, {| Id = id; UserId = userId; Amount = expense.Amount; Currency = expense.Currency; Category = expense.Category; Merchant = expense.Merchant; Description = expense.Description; Date = expense.Date |}) > 0

    /// Deletes an expense together with its anomalies in one transaction.
    let deleteExpense userId (id: int) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        conn.Execute("DELETE FROM Anomalies WHERE UserId = @UserId AND ExpenseId = @Id", {| UserId = userId; Id = id |}, tx) |> ignore
        let affected = conn.Execute("DELETE FROM Expenses WHERE UserId = @UserId AND Id = @Id", {| UserId = userId; Id = id |}, tx)
        tx.Commit()
        affected > 0

    /// Applies one change to the listed expenses that belong to the user.
    let bulkDelete userId (ids: int list) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        conn.Execute("DELETE FROM Anomalies WHERE UserId=@UserId AND ExpenseId IN @Ids", {| UserId=userId; Ids=ids |}, tx) |> ignore
        let changed = conn.Execute("DELETE FROM Expenses WHERE UserId=@UserId AND Id IN @Ids", {| UserId=userId; Ids=ids |}, tx)
        tx.Commit()
        changed

    let bulkCategorize userId (ids: int list) (category: string) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("UPDATE Expenses SET Category=@Category, ImportUnedited=0 WHERE UserId=@UserId AND Id IN @Ids", {| UserId=userId; Ids=ids; Category=category |})

    /// Renames a category everywhere. When both names already have a budget in
    /// one currency, the budget of the new name stays.
    let renameCategory userId (source: string) (target: string) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        let p = {| UserId=userId; Source=source; Target=target |}
        let changed = conn.Execute("UPDATE Expenses SET Category=@Target WHERE UserId=@UserId AND Category=@Source", p, tx)
        conn.Execute("""UPDATE OR IGNORE Budgets SET Category=@Target WHERE UserId=@UserId AND Category=@Source;
            DELETE FROM Budgets WHERE UserId=@UserId AND Category=@Source AND @Source<>@Target;
            UPDATE CategoryRules SET Category=@Target WHERE UserId=@UserId AND Category=@Source""", p, tx) |> ignore
        tx.Commit()
        changed

    [<CLIMutable>]
    type private AnomalyKey = { ExpenseId : int; RuleCode : string }

    /// (ExpenseId, RuleCode) pairs the user has already marked as resolved.
    let getResolvedAnomalyKeys userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<AnomalyKey>("SELECT ExpenseId, RuleCode FROM Anomalies WHERE UserId = @UserId AND IsResolved = 1", {| UserId = userId |})
        |> Seq.map (fun k -> k.ExpenseId, k.RuleCode)
        |> List.ofSeq

    /// Synchronize findings atomically, preserving IDs and concurrent dismissals.
    /// Only differences are written, so a rerun does not hold the write lock for long.
    let replaceUnresolvedAnomalies userId (anomalies: Anomaly list) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        let pending = System.Collections.Generic.Dictionary<struct (int * string), Anomaly>()
        for anomaly in anomalies do pending.[struct (anomaly.ExpenseId, anomaly.RuleCode)] <- anomaly
        let outdated = ResizeArray<int>()
        for known in conn.Query<Anomaly>("SELECT * FROM Anomalies WHERE UserId=@UserId AND IsResolved=0", {| UserId = userId |}, tx, buffered = false) do
            let key = struct (known.ExpenseId, known.RuleCode)
            match pending.TryGetValue key with
            | true, fresh ->
                if known.Typical = fresh.Typical && known.Score = fresh.Score && known.Severity = fresh.Severity && known.Reason = fresh.Reason && known.Recommendation = fresh.Recommendation then
                    pending.Remove key |> ignore
            | _ -> outdated.Add known.Id
        for id in outdated do
            conn.Execute("DELETE FROM Anomalies WHERE Id=@Id", {| Id = id |}, tx) |> ignore
        for anomaly in pending.Values do
            let parameters = {| anomaly with UserId = userId |}
            conn.Execute("""
                UPDATE Anomalies SET Score=@Score, Severity=@Severity, Reason=@Reason, Recommendation=@Recommendation, Typical=@Typical
                WHERE UserId=@UserId AND ExpenseId=@ExpenseId AND RuleCode=@RuleCode AND IsResolved=0;
                INSERT INTO Anomalies (UserId, ExpenseId, RuleCode, Score, Severity, Reason, Recommendation, DetectedAt, IsResolved, Typical)
                SELECT @UserId, @ExpenseId, @RuleCode, @Score, @Severity, @Reason, @Recommendation, @DetectedAt, 0, @Typical
                WHERE EXISTS (SELECT 1 FROM Expenses WHERE Id=@ExpenseId AND UserId=@UserId)
                AND NOT EXISTS (SELECT 1 FROM Anomalies WHERE UserId=@UserId AND ExpenseId=@ExpenseId
                    AND (RuleCode=@RuleCode OR (RuleCode='LEGACY' AND IsResolved=1)));
            """, parameters, tx) |> ignore
        tx.Commit()

    let resolveAnomaly userId (id: int) =
        use conn = new SqliteConnection(connectionString)
        let sql = "UPDATE Anomalies SET IsResolved = 1, ResolvedAt = @Now WHERE Id = @Id AND UserId = @UserId"
        conn.Execute(sql, {| Id = id; UserId = userId; Now = DateTime.UtcNow |}) > 0

    /// Puts a dismissed finding back on the list.
    let reopenAnomaly userId (id: int) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("UPDATE Anomalies SET IsResolved=0, ResolvedAt=NULL WHERE Id=@Id AND UserId=@UserId AND IsResolved=1", {| Id=id; UserId=userId |}) > 0

    let resolveAll userId =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("UPDATE Anomalies SET IsResolved=1, ResolvedAt=@Now WHERE UserId=@UserId AND IsResolved=0", {| UserId=userId; Now=DateTime.UtcNow |})

    let getAnomalyViews userId (dismissed: bool) =
        use conn = new SqliteConnection(connectionString)
        conn.Query<AnomalyView>("""SELECT a.Id,a.ExpenseId,a.RuleCode,a.Score,a.Severity,a.Reason,a.Recommendation,a.DetectedAt,
                a.IsResolved,a.ResolvedAt,a.Typical,e.Merchant,e.Category,e.Amount,e.Currency,e.Date
            FROM Anomalies a JOIN Expenses e ON e.Id=a.ExpenseId
            WHERE a.UserId=@UserId AND a.IsResolved=@Dismissed
            ORDER BY CASE WHEN @Dismissed THEN a.ResolvedAt END DESC, a.Score DESC, e.Date DESC, a.Id LIMIT 200""",
            {| UserId=userId; Dismissed=dismissed |}) |> List.ofSeq

    let getMutes userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<AnomalyMute>("SELECT Id,RuleCode,Merchant FROM AnomalyMutes WHERE UserId=@UserId ORDER BY Merchant,RuleCode", {| UserId=userId |}) |> List.ofSeq

    /// Stops one rule for the merchant behind a finding.
    let muteFromAnomaly userId (anomalyId: int) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("""INSERT INTO AnomalyMutes(UserId,RuleCode,Merchant)
            SELECT a.UserId,a.RuleCode,e.Merchant FROM Anomalies a JOIN Expenses e ON e.Id=a.ExpenseId
            WHERE a.Id=@Id AND a.UserId=@UserId AND a.RuleCode<>'LEGACY'
                AND (SELECT COUNT(*) FROM AnomalyMutes WHERE UserId=@UserId)<500
            ON CONFLICT DO UPDATE SET Merchant=excluded.Merchant""", {| Id=anomalyId; UserId=userId |}) > 0

    let deleteMute userId (id: int) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("DELETE FROM AnomalyMutes WHERE Id=@Id AND UserId=@UserId", {| Id=id; UserId=userId |}) > 0

    let getAnomalies userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<Anomaly>("SELECT * FROM Anomalies WHERE UserId = @UserId AND IsResolved = 0 ORDER BY DetectedAt DESC LIMIT 100", {| UserId = userId |}) |> List.ofSeq

    /// The expense of every open anomaly, once per anomaly.
    let getOpenAnomalyExpenseIds userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<int>("SELECT ExpenseId FROM Anomalies WHERE UserId=@UserId AND IsResolved=0", {| UserId=userId |}) |> List.ofSeq

    let setBudget userId (category: string) (currency: string) (limit: decimal) =
        use conn = new SqliteConnection(connectionString)
        let sql = """
            INSERT INTO Budgets (UserId, Category, Currency, LimitAmount)
            SELECT @UserId, @Category, @Currency, @LimitAmount
            WHERE (SELECT COUNT(*) FROM Budgets WHERE UserId=@UserId) < @Max
                OR EXISTS (SELECT 1 FROM Budgets WHERE UserId=@UserId AND Category=@Category AND Currency=@Currency)
            ON CONFLICT(UserId, Category, Currency) DO UPDATE SET LimitAmount=excluded.LimitAmount"""
        conn.Execute(sql, {| UserId = userId; Category = category; Currency = currency; LimitAmount = limit; Max = MaxBudgetsPerUser |}) > 0

    let deleteBudget userId (category: string) (currency: string) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("DELETE FROM Budgets WHERE UserId = @UserId AND Category = @Category AND Currency = @Currency", {| UserId = userId; Category = category; Currency = currency |}) > 0

    let getBudgets userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<Budget>("SELECT * FROM Budgets WHERE UserId = @UserId", {| UserId = userId |}) |> List.ofSeq

    let getUserByUsername (username: string) =
        use conn = new SqliteConnection(connectionString)
        conn.Query<User>("SELECT * FROM Users WHERE Username = @Username", {| Username = username |}) |> Seq.tryHead

    let getUserById (id: int) =
        use conn = new SqliteConnection(connectionString)
        conn.Query<User>("SELECT * FROM Users WHERE Id = @Id", {| Id = id |}) |> Seq.tryHead

    let updatePassword userId (passwordHash: string) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("UPDATE Users SET PasswordHash = @PasswordHash, SessionVersion = lower(hex(randomblob(32))) WHERE Id = @Id", {| Id = userId; PasswordHash = passwordHash |}) > 0

    /// The account for a sign-in form: the exact name, or the only one that
    /// differs just by letter case. Guests have no password to sign in with.
    let findForSignIn (username: string) =
        use conn = new SqliteConnection(connectionString)
        match conn.Query<User>("SELECT * FROM Users WHERE Username=@Username COLLATE NOCASE AND IsGuest=0 LIMIT 3", {| Username=username |}) |> List.ofSeq with
        | [ only ] -> Some only
        | several -> several |> List.tryFind (fun u -> u.Username = username)

    /// None when the name is taken, also when it differs only by letter case.
    let tryCreateUser (username: string) (passwordHash: string) =
        use conn = new SqliteConnection(connectionString)
        conn.Query<User>("""INSERT INTO Users(Username,PasswordHash,SessionVersion,CreatedAt)
            SELECT @Username,@PasswordHash,lower(hex(randomblob(32))),@Now
            WHERE NOT EXISTS(SELECT 1 FROM Users WHERE Username=@Username COLLATE NOCASE)
            RETURNING *""", {| Username=username; PasswordHash=passwordHash; Now=DateTime.UtcNow |}) |> Seq.tryHead

    let createUser username passwordHash =
        match tryCreateUser username passwordHash with
        | Some user -> user
        | None -> invalidOp "Username already exists"

    /// Seeds an admin account only when ADMIN_USERNAME and ADMIN_PASSWORD are
    /// provided via environment; never ships a hardcoded default credential.
    let seedAdmin () =
        let username = Environment.GetEnvironmentVariable("ADMIN_USERNAME")
        let password = Environment.GetEnvironmentVariable("ADMIN_PASSWORD")
        if not (String.IsNullOrWhiteSpace username) && not (String.IsNullOrWhiteSpace password) then
            match getUserByUsername username with
            | None ->
                let hash = BCrypt.Net.BCrypt.HashPassword(password)
                createUser username hash |> ignore
            | Some _ -> ()

    let getCSharpConnection userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<CSharpConnection>("SELECT * FROM CSharpConnections WHERE UserId=@UserId", {| UserId=userId |}) |> Seq.tryHead

    let getPlannedSubscriptions userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<PlannedSubscription>("SELECT SourceId,Name,Cost,Currency,BillingPeriod,NextBillingDate,Category,IsActive,UpdatedAt FROM PlannedSubscriptions WHERE UserId=@UserId ORDER BY Name,SourceId", {| UserId=userId |}) |> List.ofSeq

    let getIntegrationPriceAlerts userId =
        use conn = new SqliteConnection(connectionString)
        conn.Query<IntegrationPriceAlert>("SELECT SourceId,Name,OldCost,NewCost,Currency,DetectedAt FROM IntegrationPriceAlerts WHERE UserId=@UserId ORDER BY DetectedAt DESC", {| UserId=userId |}) |> List.ofSeq

    let saveCSharpSnapshot userId ciphertext (snapshot: CSharpSnapshot) (now: DateTime) =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        conn.Execute("""INSERT INTO CSharpConnections(UserId,TokenCiphertext,LastSyncedAt,LastAttemptAt,TokenExpiresAt,Status)
            VALUES(@UserId,@Token,@Now,@Now,@Expires,'ok') ON CONFLICT(UserId) DO UPDATE SET
            TokenCiphertext=@Token,LastSyncedAt=@Now,LastAttemptAt=@Now,TokenExpiresAt=@Expires,Status='ok'""",
            {| UserId=userId; Token=ciphertext; Now=now; Expires=snapshot.TokenExpiresAt |}, tx) |> ignore
        for s in snapshot.Subscriptions do
            conn.Execute("""INSERT INTO IntegrationPriceAlerts(UserId,SourceId,Name,OldCost,NewCost,Currency,DetectedAt)
                SELECT @UserId,@SourceId,@Name,Cost,@Cost,Currency,@Now FROM PlannedSubscriptions
                WHERE UserId=@UserId AND SourceId=@SourceId AND IsActive=1 AND @IsActive=1
                    AND Currency=@Currency AND @Cost>Cost
                ON CONFLICT(UserId,SourceId) DO UPDATE SET Name=excluded.Name,OldCost=excluded.OldCost,
                    NewCost=excluded.NewCost,Currency=excluded.Currency,DetectedAt=excluded.DetectedAt""",
                {| UserId=userId; SourceId=s.SourceId; Name=s.Name; Cost=s.Cost; Currency=s.Currency; IsActive=s.IsActive; Now=now |}, tx) |> ignore
        conn.Execute("DELETE FROM PlannedSubscriptions WHERE UserId=@UserId", {| UserId=userId |}, tx) |> ignore
        for s in snapshot.Subscriptions do
            conn.Execute("""INSERT INTO PlannedSubscriptions(UserId,SourceId,Name,Cost,Currency,BillingPeriod,NextBillingDate,Category,IsActive,UpdatedAt)
                VALUES(@UserId,@SourceId,@Name,@Cost,@Currency,@BillingPeriod,@NextBillingDate,@Category,@IsActive,@UpdatedAt)""",
                {| UserId=userId; SourceId=s.SourceId; Name=s.Name; Cost=s.Cost; Currency=s.Currency; BillingPeriod=s.BillingPeriod; NextBillingDate=s.NextBillingDate; Category=s.Category; IsActive=s.IsActive; UpdatedAt=s.UpdatedAt |}, tx) |> ignore
        conn.Execute("""DELETE FROM IntegrationPriceAlerts WHERE UserId=@UserId AND NOT EXISTS (
            SELECT 1 FROM PlannedSubscriptions p WHERE p.UserId=@UserId AND p.SourceId=IntegrationPriceAlerts.SourceId
                AND p.IsActive=1 AND p.Currency=IntegrationPriceAlerts.Currency AND p.Cost=IntegrationPriceAlerts.NewCost)""", {| UserId=userId |}, tx) |> ignore
        tx.Commit()

    let markCSharpSyncFailure userId status (now: DateTime) =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("UPDATE CSharpConnections SET Status=@Status,LastAttemptAt=@Now WHERE UserId=@UserId", {| UserId=userId; Status=status; Now=now |}) |> ignore

    let dismissIntegrationPriceAlert userId sourceId =
        use conn = new SqliteConnection(connectionString)
        conn.Execute("DELETE FROM IntegrationPriceAlerts WHERE UserId=@UserId AND SourceId=@SourceId", {| UserId=userId; SourceId=sourceId |}) > 0

    let disconnectCSharp userId =
        use conn = new SqliteConnection(connectionString)
        conn.Open()
        use tx = conn.BeginTransaction()
        for table in ["IntegrationPriceAlerts";"PlannedSubscriptions";"CSharpConnections"] do
            conn.Execute(sprintf "DELETE FROM %s WHERE UserId=@UserId" table, {| UserId=userId |}, tx) |> ignore
        tx.Commit()
