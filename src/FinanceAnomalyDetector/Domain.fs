namespace FinanceAnomalyDetector

open System

[<CLIMutable>]
type Expense = {
    Id : int
    UserId : int
    Amount : decimal
    Currency : string
    Category : string
    Merchant : string
    Description : string
    Date : DateTime
    CreatedAt : DateTime
}

[<CLIMutable>]
type Anomaly = {
    Id : int
    UserId : int
    ExpenseId : int
    RuleCode : string
    Score : int
    Severity : string
    Reason : string
    Recommendation : string
    DetectedAt : DateTime
    IsResolved : bool
}

[<CLIMutable>]
type Budget = {
    Currency : string
    UserId : int
    Category : string
    LimitAmount : decimal
}

[<CLIMutable>]
type User = {
    Id : int
    Username : string
    PasswordHash : string
    SessionVersion : string
    CreatedAt : DateTime
    IsGuest : bool
    ExpiresAt : Nullable<DateTime>
}

type LoginRequest = {
    Username : string
    Password : string
}

type SignInRequest = {
    Username : string
    Password : string
    Remember : bool
}

type ImportResult = {
    ImportedRows : int
    SkippedRows : int
    ValidationErrors : string list
}

type ExpenseDto = {
    Amount : decimal
    Currency : string
    Category : string
    Merchant : string
    Description : string
    Date : DateTime
}

type ExpenseQuery = {
    Page : int
    PageSize : int
    Category : string option
    Search : string option
    From : DateTime option
    To : DateTime option
    Currency : string option
    MinAmount : decimal option
    MaxAmount : decimal option
    Sort : string
}

type ExpensePage = {
    Items : Expense list
    Total : int
    Page : int
    PageSize : int
}

type ChangePasswordRequest = {
    OldPassword : string
    NewPassword : string
}

[<CLIMutable>]
type CsvColumns = {
    [<System.Text.Json.Serialization.JsonRequired>] Date : int
    [<System.Text.Json.Serialization.JsonRequired>] Amount : int
    [<System.Text.Json.Serialization.JsonRequired>] Currency : int
    [<System.Text.Json.Serialization.JsonRequired>] Category : int
    [<System.Text.Json.Serialization.JsonRequired>] Merchant : int
    [<System.Text.Json.Serialization.JsonRequired>] Description : int
}

[<CLIMutable>]
type CsvOptions = {
    Columns : CsvColumns
    Delimiter : string
    DateFormat : string
    DecimalSeparator : string
    ExpenseSign : string
    DefaultCurrency : string
    DefaultCategory : string
}

type CsvPreviewRow = {
    RowNumber : int
    Status : string
    Expense : ExpenseDto option
    Errors : string list
}

[<CLIMutable>]
type CsvCommitRequest = {
    [<System.Text.Json.Serialization.JsonRequired>] SkipDuplicates : bool
}

[<CLIMutable>]
type ImportBatch = {
    Id : string
    UserId : int
    FileName : string
    Status : string
    CreatedAt : DateTime
    ExpiresAt : DateTime
    ValidRows : int
    InvalidRows : int
    IgnoredRows : int
    DuplicateRows : int
    ImportedRows : int
    SkippedDuplicates : int
    UndoDeletedRows : int
    UndoPreservedRows : int
}
[<CLIMutable>]
type PlannedSubscription = {
    SourceId : string
    Name : string
    [<System.Text.Json.Serialization.JsonRequired>]
    Cost : decimal
    Currency : string
    BillingPeriod : string
    NextBillingDate : DateTime
    Category : string
    [<System.Text.Json.Serialization.JsonRequired>]
    IsActive : bool
    UpdatedAt : DateTime
}

[<CLIMutable>]
type CSharpSnapshot = {
    SchemaVersion : int
    GeneratedAt : DateTime
    TokenExpiresAt : DateTime
    Subscriptions : PlannedSubscription list
}

[<CLIMutable>]
type CSharpConnection = {
    UserId : int
    TokenCiphertext : string
    LastSyncedAt : DateTime
    LastAttemptAt : DateTime
    TokenExpiresAt : DateTime
    Status : string
}

[<CLIMutable>]
type IntegrationPriceAlert = {
    SourceId : string
    Name : string
    OldCost : decimal
    NewCost : decimal
    Currency : string
    DetectedAt : DateTime
}

[<CLIMutable>]
type ConnectCSharpRequest = { Token : string }
