namespace FinanceAnomalyDetector

open System
open System.Text.RegularExpressions

module Validation =
    let private usernameRegex = Regex(@"^[a-zA-Z0-9._-]{3,50}$", RegexOptions.Compiled)

    [<Literal>]
    let MinPasswordLength = 12

    let validatePassword (password: string) =
        let errors = [
            if isNull password || password.Length < MinPasswordLength then
                yield sprintf "Password must be at least %d characters." MinPasswordLength
            if not (isNull password) && System.Text.Encoding.UTF8.GetByteCount(password) > 72 then
                yield "Password must be at most 72 UTF-8 bytes."
        ]
        if errors.IsEmpty then Ok () else Error errors

    // Legacy login accepts bounded older passwords; new passwords respect BCrypt's 72-byte limit.
    let validLogin (dto: LoginRequest) =
        not (isNull dto.Username) && dto.Username.Length <= 50
        && not (String.IsNullOrEmpty dto.Password) && dto.Password.Length <= 128

    let validateRegistration (username: string) (password: string) =
        let usernameErrors = [
            if isNull username || not (usernameRegex.IsMatch(username)) then
                yield "Username must be 3-50 characters using only letters, digits, dot, underscore or dash."
        ]
        let passwordErrors = match validatePassword password with Ok () -> [] | Error errs -> errs
        match usernameErrors @ passwordErrors with
        | [] -> Ok ()
        | errors -> Error errors

    let isValidAmount (amount: decimal) =
        amount > 0m && amount < 100000000m

    let isValidString (maxLength: int) (str: string) =
        not (String.IsNullOrWhiteSpace(str)) && str.Length <= maxLength

    let validateExpense (dto: ExpenseDto) =
        let errors = [
            if not (isValidAmount dto.Amount) then yield "Amount must be greater than 0 and less than 100,000,000."
            if isNull dto.Currency || not (Regex.IsMatch(dto.Currency.Trim(), "^[a-zA-Z]{3}$")) then yield "Currency must be a three-letter code (e.g. RON, EUR, USD)."
            if not (isValidString 100 dto.Category) then yield "Category is required and max 100 chars."
            if not (isValidString 200 dto.Merchant) then yield "Merchant is required and max 200 chars."
            if not (isNull dto.Description) && dto.Description.Length > 500 then yield "Description max 500 chars."
            if dto.Date.Year < 1900 || dto.Date.Year > 2100 then yield "Date must be between 1900 and 2100."
        ]

        if errors.IsEmpty then
            Ok { dto with Currency = dto.Currency.Trim().ToUpperInvariant(); Category = dto.Category.Trim(); Merchant = dto.Merchant.Trim(); Description = if isNull dto.Description then "" else dto.Description.Trim() }
        else Error errors
