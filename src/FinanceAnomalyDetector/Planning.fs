namespace FinanceAnomalyDetector

open System
open Dapper
open Microsoft.Data.Sqlite

/// Income, savings goals and the account's own categorisation rules.
module Planning =
    [<Literal>]
    let MaxIncomes = 5000
    [<Literal>]
    let MaxGoals = 50
    [<Literal>]
    let MaxGoalEntries = 1000
    [<Literal>]
    let MaxRules = 200
    [<Literal>]
    let MaxProfiles = 20

    let private connect () =
        let conn = new SqliteConnection(Storage.connectionString)
        conn.Open()
        conn

    let private text (value: string) = if isNull value then "" else value.Trim()
    let private validDate (date: DateTime) = date.Year >= 1900 && date.Year <= 2100

    // ---- income ----

    let validateIncome (dto: IncomeDto) =
        let errors = [
            if not (Validation.isValidAmount dto.Amount) then "Amount must be greater than 0 and less than 100,000,000."
            if not (Validation.isCurrency (text dto.Currency)) then "Currency must be a three-letter code (e.g. RON, EUR, USD)."
            if not (Validation.isValidString 100 dto.Source && Validation.isSingleLine dto.Source) then "Source is required and max 100 characters."
            if (text dto.Note).Length > 300 then "Note max 300 characters."
            if not (validDate dto.Date) then "Date must be between 1900 and 2100." ]
        if errors.IsEmpty then Ok { dto with Currency=(text dto.Currency).ToUpperInvariant(); Source=text dto.Source; Note=text dto.Note }
        else Error errors

    let incomes userId : Income list =
        use conn = connect ()
        conn.Query<Income>("SELECT Id,Amount,Currency,Source,Note,Date FROM Incomes WHERE UserId=@UserId ORDER BY Date DESC, Id DESC", {| UserId=userId |}) |> List.ofSeq

    /// None when the account already holds the maximum.
    let addIncome userId (dto: IncomeDto) : Income option =
        use conn = connect ()
        conn.Query<Income>("""INSERT INTO Incomes(UserId,Amount,Currency,Source,Note,Date)
            SELECT @UserId,@Amount,@Currency,@Source,@Note,@Date WHERE (SELECT COUNT(*) FROM Incomes WHERE UserId=@UserId)<@Max
            RETURNING Id,Amount,Currency,Source,Note,Date""",
            {| UserId=userId; Amount=dto.Amount; Currency=dto.Currency; Source=dto.Source; Note=dto.Note; Date=dto.Date; Max=MaxIncomes |}) |> Seq.tryHead

    let updateIncome userId id (dto: IncomeDto) =
        use conn = connect ()
        conn.Execute("UPDATE Incomes SET Amount=@Amount,Currency=@Currency,Source=@Source,Note=@Note,Date=@Date WHERE Id=@Id AND UserId=@UserId",
            {| Id=id; UserId=userId; Amount=dto.Amount; Currency=dto.Currency; Source=dto.Source; Note=dto.Note; Date=dto.Date |}) > 0

    let deleteIncome userId (id: int) =
        use conn = connect ()
        conn.Execute("DELETE FROM Incomes WHERE Id=@Id AND UserId=@UserId", {| Id=id; UserId=userId |}) > 0

    // ---- goals ----

    type GoalProgress = {
        Id : int
        Name : string
        Currency : string
        TargetAmount : decimal
        Deadline : DateTime option
        Saved : decimal
        Percentage : decimal
        /// What has to be put aside each month to arrive on time.
        MonthlyNeeded : decimal option
        /// Average put aside per month so far, over at most six months.
        MonthlyPace : decimal
        /// When the goal is reached at that pace.
        ExpectedDate : DateTime option
        Entries : GoalEntry list
    }

    let progress (today: DateTime) (goal: Goal) (entries: GoalEntry list) =
        let saved = entries |> List.sumBy (fun e -> e.Amount)
        let remaining = max 0m (goal.TargetAmount - saved)
        let start = entries |> List.map (fun e -> e.Date.Date) |> List.fold min (min goal.CreatedAt.Date today.Date)
        let from = max start (today.Date.AddMonths -6)
        let months = max 1m (decimal (today.Date - from).TotalDays / 30.4375m)
        let recent = entries |> List.filter (fun e -> e.Date.Date >= from && e.Date.Date <= today.Date) |> List.sumBy (fun e -> e.Amount)
        let pace = Math.Round(recent / months, 2)
        { Id=goal.Id; Name=goal.Name; Currency=goal.Currency; TargetAmount=goal.TargetAmount
          Deadline=Option.ofNullable goal.Deadline; Saved=saved
          Percentage=Math.Round(max 0m (saved / goal.TargetAmount * 100m), 1)
          MonthlyNeeded=
            Option.ofNullable goal.Deadline |> Option.map (fun deadline ->
                let left = decimal (deadline.Date - today.Date).TotalDays / 30.4375m
                Math.Round(remaining / max 1m left, 2))
          MonthlyPace=pace
          ExpectedDate=
            if remaining = 0m || pace <= 0m || remaining / pace > 600m then None
            else Some (today.Date.AddDays(float (Math.Ceiling(remaining / pace * 30.4375m))))
          Entries=entries |> List.sortByDescending (fun e -> e.Date, e.Id) }

    let validateGoal (dto: GoalDto) =
        let errors = [
            if not (Validation.isValidString 100 dto.Name && Validation.isSingleLine dto.Name) then "Name is required and max 100 characters."
            if not (Validation.isValidAmount dto.TargetAmount) then "Target must be greater than 0 and less than 100,000,000."
            if not (Validation.isCurrency (text dto.Currency)) then "Currency must be a three-letter code (e.g. RON, EUR, USD)."
            if dto.Deadline.HasValue && not (validDate dto.Deadline.Value) then "Deadline must be between 1900 and 2100." ]
        if errors.IsEmpty then Ok { dto with Name=text dto.Name; Currency=(text dto.Currency).ToUpperInvariant() } else Error errors

    let goals userId today =
        use conn = connect ()
        let entries =
            conn.Query<GoalEntry>("SELECT Id,GoalId,Amount,Note,Date FROM GoalEntries WHERE UserId=@UserId", {| UserId=userId |})
            |> List.ofSeq |> List.groupBy (fun e -> e.GoalId) |> Map.ofList
        conn.Query<Goal>("SELECT Id,Name,TargetAmount,Currency,Deadline,CreatedAt FROM Goals WHERE UserId=@UserId ORDER BY Id", {| UserId=userId |})
        |> Seq.map (fun g -> progress today g (Map.tryFind g.Id entries |> Option.defaultValue [])) |> List.ofSeq

    let addGoal userId (dto: GoalDto) =
        use conn = connect ()
        conn.Query<int>("""INSERT INTO Goals(UserId,Name,TargetAmount,Currency,Deadline,CreatedAt)
            SELECT @UserId,@Name,@Target,@Currency,@Deadline,@Now WHERE (SELECT COUNT(*) FROM Goals WHERE UserId=@UserId)<@Max RETURNING Id""",
            {| UserId=userId; Name=dto.Name; Target=dto.TargetAmount; Currency=dto.Currency; Deadline=dto.Deadline; Now=DateTime.UtcNow; Max=MaxGoals |}) |> Seq.tryHead

    let updateGoal userId id (dto: GoalDto) =
        use conn = connect ()
        conn.Execute("UPDATE Goals SET Name=@Name,TargetAmount=@Target,Currency=@Currency,Deadline=@Deadline WHERE Id=@Id AND UserId=@UserId",
            {| Id=id; UserId=userId; Name=dto.Name; Target=dto.TargetAmount; Currency=dto.Currency; Deadline=dto.Deadline |}) > 0

    let deleteGoal userId (id: int) =
        use conn = connect ()
        conn.Execute("DELETE FROM Goals WHERE Id=@Id AND UserId=@UserId", {| Id=id; UserId=userId |}) > 0

    /// Negative amounts take money out, but never more than is there.
    let addGoalEntry userId goalId (dto: GoalEntryDto) =
        if dto.Amount = 0m || not (Validation.isValidAmount (abs dto.Amount)) then Error (400, "Amount must not be zero and must be below 100,000,000.")
        elif (text dto.Note).Length > 200 then Error (400, "Note max 200 characters.")
        elif not (validDate dto.Date) then Error (400, "Date must be between 1900 and 2100.")
        else
            use conn = connect ()
            use tx = conn.BeginTransaction()
            let p = {| GoalId=goalId; UserId=userId; Amount=dto.Amount; Note=text dto.Note; Date=dto.Date |}
            if conn.QuerySingle<int>("SELECT COUNT(*) FROM Goals WHERE Id=@GoalId AND UserId=@UserId", p, tx) = 0 then Error (404, "Goal not found")
            elif conn.QuerySingle<int>("SELECT COUNT(*) FROM GoalEntries WHERE GoalId=@GoalId", p, tx) >= MaxGoalEntries then
                Error (409, sprintf "A goal can hold at most %d entries." MaxGoalEntries)
            elif conn.Query<decimal>("SELECT Amount FROM GoalEntries WHERE GoalId=@GoalId", p, tx) |> Seq.sum |> (+) dto.Amount < 0m then
                Error (409, "You cannot take out more than you have saved.")
            else
                conn.Execute("INSERT INTO GoalEntries(GoalId,UserId,Amount,Note,Date) VALUES(@GoalId,@UserId,@Amount,@Note,@Date)", p, tx) |> ignore
                tx.Commit()
                Ok ()

    let deleteGoalEntry userId (goalId: int) (id: int) =
        use conn = connect ()
        conn.Execute("DELETE FROM GoalEntries WHERE Id=@Id AND GoalId=@GoalId AND UserId=@UserId", {| Id=id; GoalId=goalId; UserId=userId |}) > 0

    // ---- categorisation rules ----

    let private kinds = [ "exact"; "starts"; "contains" ]

    let validateRule (dto: CategoryRuleDto) =
        let errors = [
            if not (Validation.isValidString 200 dto.Pattern && Validation.isSingleLine dto.Pattern) || (text dto.Pattern).Length < 2 then "Enter at least two characters of the merchant name."
            if not (Validation.isValidString 100 dto.Category && Validation.isSingleLine dto.Category) then "Category is required and max 100 characters."
            if not (List.contains dto.MatchKind kinds) then "Choose exact, starts or contains." ]
        if errors.IsEmpty then Ok { dto with Pattern=text dto.Pattern; Category=text dto.Category } else Error errors

    let private matches (rule: CategoryRule) (merchant: string) =
        match rule.MatchKind with
        | "exact" -> merchant.Equals(rule.Pattern, StringComparison.OrdinalIgnoreCase)
        | "starts" -> merchant.StartsWith(rule.Pattern, StringComparison.OrdinalIgnoreCase)
        | _ -> merchant.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase)

    /// The most specific rule wins: exact before starts before contains, then
    /// the longer pattern, then the older rule.
    let ruleFor (rules: CategoryRule list) (merchant: string) =
        rules |> List.filter (fun r -> matches r merchant)
        |> List.sortBy (fun r -> List.findIndex ((=) r.MatchKind) kinds, -r.Pattern.Length, r.Id)
        |> List.tryHead

    let rules userId : CategoryRule list =
        use conn = connect ()
        conn.Query<CategoryRule>("SELECT Id,Pattern,MatchKind,Category FROM CategoryRules WHERE UserId=@UserId ORDER BY Id", {| UserId=userId |}) |> List.ofSeq

    let addRule userId (dto: CategoryRuleDto) : CategoryRule option =
        use conn = connect ()
        use tx = conn.BeginTransaction()
        let p = {| UserId=userId; Pattern=dto.Pattern; MatchKind=dto.MatchKind; Category=dto.Category; Max=MaxRules |}
        // A second rule for the same pattern would never apply, so it replaces the first.
        conn.Execute("DELETE FROM CategoryRules WHERE UserId=@UserId AND MatchKind=@MatchKind AND Pattern=@Pattern COLLATE NOCASE", p, tx) |> ignore
        let added =
            conn.Query<CategoryRule>("""INSERT INTO CategoryRules(UserId,Pattern,MatchKind,Category)
                SELECT @UserId,@Pattern,@MatchKind,@Category WHERE (SELECT COUNT(*) FROM CategoryRules WHERE UserId=@UserId)<@Max
                RETURNING Id,Pattern,MatchKind,Category""", p, tx) |> List.ofSeq |> List.tryHead
        tx.Commit()
        added

    let deleteRule userId (id: int) =
        use conn = connect ()
        conn.Execute("DELETE FROM CategoryRules WHERE Id=@Id AND UserId=@UserId", {| Id=id; UserId=userId |}) > 0

    /// Expenses that this rule would move, or moves when `save` is set.
    let applyRule userId (id: int) save =
        let all = rules userId
        match all |> List.tryFind (fun r -> r.Id = id) with
        | None -> None
        | Some rule ->
            use conn = connect ()
            use tx = conn.BeginTransaction()
            let merchants =
                conn.Query<string>("SELECT DISTINCT Merchant FROM Expenses WHERE UserId=@UserId AND Category<>@Category", {| UserId=userId; Category=rule.Category |}, tx)
                |> Seq.filter (fun m -> ruleFor all m |> Option.exists (fun r -> r.Id = id)) |> List.ofSeq
            let mutable count = 0
            for merchant in merchants do
                let p = {| UserId=userId; Merchant=merchant; Category=rule.Category |}
                count <- count +
                    (if save then conn.Execute("UPDATE Expenses SET Category=@Category WHERE UserId=@UserId AND Merchant=@Merchant AND Category<>@Category", p, tx)
                     else conn.QuerySingle<int>("SELECT COUNT(*) FROM Expenses WHERE UserId=@UserId AND Merchant=@Merchant AND Category<>@Category", p, tx))
            tx.Commit()
            Some count

    // ---- remembered CSV layouts ----

    let importSignature (headers: string array) = Accounts.digest (String.Join('\n', headers))

    let importProfile userId (signature: string) =
        use conn = connect ()
        conn.Query<string>("SELECT OptionsJson FROM ImportProfiles WHERE UserId=@UserId AND Signature=@Signature", {| UserId=userId; Signature=signature |}) |> Seq.tryHead

    let rememberImport userId (signature: string) (options: string) =
        use conn = connect ()
        use tx = conn.BeginTransaction()
        conn.Execute("""INSERT INTO ImportProfiles(UserId,Signature,OptionsJson,UpdatedAt) VALUES(@UserId,@Signature,@Options,@Now)
            ON CONFLICT(UserId,Signature) DO UPDATE SET OptionsJson=excluded.OptionsJson,UpdatedAt=excluded.UpdatedAt;
            DELETE FROM ImportProfiles WHERE UserId=@UserId AND Signature NOT IN
                (SELECT Signature FROM ImportProfiles WHERE UserId=@UserId ORDER BY UpdatedAt DESC LIMIT @Max)""",
            {| UserId=userId; Signature=signature; Options=options; Now=DateTime.UtcNow; Max=MaxProfiles |}, tx) |> ignore
        tx.Commit()
