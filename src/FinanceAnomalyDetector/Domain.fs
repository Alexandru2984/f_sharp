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
}

type LoginRequest = {
    Username : string
    Password : string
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