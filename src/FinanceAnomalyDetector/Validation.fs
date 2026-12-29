namespace FinanceAnomalyDetector

open System
open System.Text.RegularExpressions

module Validation =
    let private usernameRegex = Regex(@"\A[a-zA-Z0-9._-]{3,50}\z", RegexOptions.Compiled)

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

    let private commonBases =
        set [ "password"; "passwordpassword"; "qwerty"; "qwertyuiop"; "administrator"; "letmein"; "letmeinplease"
              "welcome"; "iloveyou"; "changeme"; "changemeplease"; "parola"; "parolamea"; "financeanomalydetector" ]
    let private sequences = [ "01234567890123456789"; "abcdefghijklmnopqrstuvwxyz"; "qwertyuiopasdfghjklzxcvbnm" ]

    /// Length is what matters most; this only refuses what guessing tools try first.
    let validateNewPassword (username: string) (password: string) =
        match validatePassword password with
        | Error errors -> Error errors
        | Ok () ->
            let lower = password.ToLowerInvariant()
            let letters = String.filter Char.IsLetter lower
            if (Seq.distinct lower |> Seq.length) < 5
               || commonBases.Contains letters
               || sequences |> List.exists (fun s -> s.Contains lower)
               || (not (String.IsNullOrEmpty username) && username.Length >= 4 && lower.Contains(username.ToLowerInvariant())) then
                Error [ "This password is easy to guess. Use a few unrelated words, without your username." ]
            else Ok ()

    let isCurrency (value: string) = not (isNull value) && Regex.IsMatch(value, @"\A[a-zA-Z]{3}\z")

    /// Line breaks, NUL and other control characters never belong in a name.
    let isSingleLine (value: string) = isNull value || not (value |> Seq.exists Char.IsControl)

    let validateRegistration (username: string) (password: string) =
        let usernameErrors = [
            if isNull username || not (usernameRegex.IsMatch(username)) then
                yield "Username must be 3-50 characters using only letters, digits, dot, underscore or dash."
        ]
        let passwordErrors = match validateNewPassword username password with Ok () -> [] | Error errs -> errs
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
            if isNull dto.Currency || not (isCurrency (dto.Currency.Trim())) then yield "Currency must be a three-letter code (e.g. RON, EUR, USD)."
            if not (isSingleLine dto.Category && isSingleLine dto.Merchant) then yield "Category and merchant must not contain control characters."
            if not (isValidString 100 dto.Category) then yield "Category is required and max 100 chars."
            if not (isValidString 200 dto.Merchant) then yield "Merchant is required and max 200 chars."
            if not (isNull dto.Description) && dto.Description.Length > 500 then yield "Description max 500 chars."
            if dto.Date.Year < 1900 || dto.Date.Year > 2100 then yield "Date must be between 1900 and 2100."
        ]

        if errors.IsEmpty then
            Ok { dto with Currency = dto.Currency.Trim().ToUpperInvariant(); Category = dto.Category.Trim(); Merchant = dto.Merchant.Trim(); Description = if isNull dto.Description then "" else dto.Description.Trim() }
        else Error errors
