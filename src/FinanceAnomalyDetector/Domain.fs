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
    /// The usual amount this expense was compared with, when the rule has one.
    Typical : Nullable<decimal>
}

/// A finding together with the expense it is about.
[<CLIMutable>]
type AnomalyView = {
    Id : int
    ExpenseId : int
    RuleCode : string
    Score : int
    Severity : string
    Reason : string
    Recommendation : string
    DetectedAt : DateTime
    IsResolved : bool
    ResolvedAt : Nullable<DateTime>
    Typical : Nullable<decimal>
    Merchant : string
    Category : string
    Amount : decimal
    Currency : string
    Date : DateTime
}

[<CLIMutable>]
type AnomalyMute = { Id : int; RuleCode : string; Merchant : string }

type DetectionSettings = {
    OutlierDeviations : decimal
    MerchantMultiple : decimal
    HikePercent : int
    DuplicateMinutes : int
    NightStart : int
    NightEnd : int
    NewMerchantMultiple : decimal
    BurstCount : int
    DisabledRules : string list
}

[<CLIMutable>]
type Preferences = { TimeZone : string; Currency : string; DetectionJson : string }

type PreferencesDto = { TimeZone : string; Currency : string }

[<CLIMutable>]
type Income = {
    Id : int
    Amount : decimal
    Currency : string
    Source : string
    Note : string
    Date : DateTime
}

type IncomeDto = { Amount : decimal; Currency : string; Source : string; Note : string; Date : DateTime }

[<CLIMutable>]
type Goal = {
    Id : int
    Name : string
    TargetAmount : decimal
    Currency : string
    Deadline : Nullable<DateTime>
    CreatedAt : DateTime
}

type GoalDto = { Name : string; TargetAmount : decimal; Currency : string; Deadline : Nullable<DateTime> }

[<CLIMutable>]
type GoalEntry = { Id : int; GoalId : int; Amount : decimal; Note : string; Date : DateTime }

type GoalEntryDto = { Amount : decimal; Note : string; Date : DateTime }

[<CLIMutable>]
type CategoryRule = { Id : int; Pattern : string; MatchKind : string; Category : string }

type CategoryRuleDto = { Pattern : string; MatchKind : string; Category : string }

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
    /// Encrypted; empty unless the second step is on.
    TotpSecret : string
    TotpPending : string
}

type LoginRequest = {
    Username : string
    Password : string
}

type SignInRequest = {
    Username : string
    Password : string
    Remember : bool
    /// Authenticator or recovery code, for accounts with the second step on.
    Code : string
}

type RecoverRequest = { Username : string; RecoveryCode : string; Code : string; NewPassword : string }
/// The password, with a code when the second step is on, or the answer of a passkey.
type ConfirmRequest = { Password : string; Code : string; Passkey : string }
type PasskeySignInRequest = { Passkey : string; Remember : bool }
type PasskeyRequest = { Passkey : string; Name : string }
type ClaimRequest = { Username : string; Password : string; KeepData : bool }
type GuestRequest = { TimeZone : string }
type TotpEnableRequest = { Code : string }
type BulkRequest = { Ids : int list; Action : string; Category : string }
type RenameRequest = { From : string; To : string }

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
    /// Can stand in for a forgotten password.
    Passkey : string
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
