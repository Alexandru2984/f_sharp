namespace FinanceAnomalyDetector

open System
open System.Globalization
open System.IO
open System.Text.RegularExpressions
open CsvHelper
open CsvHelper.Configuration

module BankCsv =
    type Inspection = { Headers : string array; Sample : string array array; TotalRows : int; Delimiter : string }
    type Parsed = { Rows : CsvPreviewRow list; TotalRows : int; Headers : string array }

    let private check condition message = if not condition then invalidArg "CSV" message
    let private supportedDateFormats = set ["iso"; "dd/MM/yyyy"; "MM/dd/yyyy"; "dd.MM.yyyy"]

    let read (delimiter: string) (reader: TextReader) =
        check (List.contains delimiter ["auto"; ","; ";"; "\t"]) "Select comma, semicolon or tab as the delimiter."
        let config = CsvConfiguration(CultureInfo.InvariantCulture)
        config.Delimiter <- if delimiter = "auto" then "," else delimiter
        config.DetectDelimiter <- (delimiter = "auto")
        config.DetectDelimiterValues <- [|","; ";"; "\t"|]
        config.MaxFieldSize <- 2048.0
        config.ExceptionMessagesContainRawData <- false
        use csv = new CsvReader(reader, config)
        check (csv.Read()) "The CSV is empty."
        csv.ReadHeader() |> ignore
        let headers = csv.HeaderRecord
        check (not (isNull headers) && headers.Length >= 2 && headers.Length <= 32) "The CSV must have a header and between 2 and 32 columns."
        headers[0] <- headers[0].TrimStart('\uFEFF')
        check (headers |> Array.forall (fun h -> h.Length <= 100 && not (h |> Seq.exists Char.IsControl))) "Column names must have at most 100 characters and no control characters."
        let rows = ResizeArray<string array>()
        while csv.Read() do
            check (rows.Count < CsvImport.MaxRows) "CSV exceeds the maximum of 10,000 rows."
            rows.Add(Array.copy csv.Parser.Record)
        Array.copy headers, List.ofSeq rows, csv.Parser.Delimiter

    let inspect delimiter reader =
        let headers, rows, actualDelimiter = read delimiter reader
        { Headers=headers; Sample=rows |> List.truncate 5 |> List.map (Array.map (fun s -> if s.Length > 120 then s.Substring(0,120) + "…" else s)) |> Array.ofList
          TotalRows=rows.Length; Delimiter=actualDelimiter }

    let private amount separator (raw: string) =
        // Explicit decimal/group separators; reject malformed grouping and exponents.
        let normalized = raw.Trim().Replace('\u00a0',' ').Replace('\u202f',' ')
        let decimalMark, groupMark = if separator = "," then ",", "." else ".", ","
        let pattern = "^[+-]?(?:[0-9]+|[0-9]{1,3}(?:" + Regex.Escape(groupMark) + "[0-9]{3})+|[0-9]{1,3}(?: [0-9]{3})+)(?:" + Regex.Escape(decimalMark) + "[0-9]{1,8})?$"
        if not (Regex.IsMatch(normalized, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100.0))) then None
        else
            let canonical = normalized.Replace(groupMark, "").Replace(" ", "").Replace(decimalMark, ".")
            match Decimal.TryParse(canonical, NumberStyles.AllowLeadingSign ||| NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) with
            | true, value -> Some value
            | _ -> None

    let parse (options: CsvOptions) reader =
        check (not (isNull (box options)) && not (isNull (box options.Columns))) "Column mapping is required."
        check (Set.contains options.DateFormat supportedDateFormats) "Choose an explicit supported date format."
        check (options.DecimalSeparator = "." || options.DecimalSeparator = ",") "Choose dot or comma as the decimal separator."
        check (options.ExpenseSign = "positive" || options.ExpenseSign = "negative") "Choose whether positive or negative amounts represent expenses."
        check (not (isNull options.DefaultCurrency) && Regex.IsMatch(options.DefaultCurrency, @"\A[A-Za-z]{3}\z")) "A three-letter default currency is required."
        check (Validation.isValidString 100 options.DefaultCategory) "A default category of at most 100 characters is required."
        let headers, source, _ = read options.Delimiter reader
        let c = options.Columns
        let indices = [c.Date; c.Amount; c.Currency; c.Category; c.Merchant; c.Description]
        check (c.Date >= 0 && c.Amount >= 0 && (indices |> List.forall (fun i -> i >= -1 && i < headers.Length))) "Date and amount columns are required; every selected column must exist."
        let selected = indices |> List.filter ((<=) 0)
        check ((List.distinct selected).Length = selected.Length) "Each CSV column can be mapped to only one field."
        let formats = if options.DateFormat = "iso" then [|"yyyy-MM-dd"; "yyyy-MM-dd'T'HH:mm:ss"; "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"|] else [|options.DateFormat|]
        let rows = source |> List.mapi (fun index cells ->
            let rowNumber = index + 2
            let invalid errors = { RowNumber=rowNumber; Status="invalid"; Expense=None; Errors=errors }
            if cells.Length <> headers.Length then invalid ["The number of fields differs from the header."]
            else
                let field column fallback = if column < 0 || String.IsNullOrWhiteSpace cells[column] then fallback else cells[column].Trim()
                match amount options.DecimalSeparator (field c.Amount ""), DateTime.TryParseExact(field c.Date "", formats, CultureInfo.InvariantCulture, DateTimeStyles.None) with
                | Some signed, (true, date) ->
                    if signed <= -100000000m || signed >= 100000000m then invalid ["Amount must be less than 100,000,000 in absolute value."]
                    elif signed = 0m || (options.ExpenseSign = "positive" && signed < 0m) || (options.ExpenseSign = "negative" && signed > 0m) then
                        { RowNumber=rowNumber; Status="ignored"; Expense=None; Errors=["Zero amount or opposite direction; no expense will be created."] }
                    else
                        let value = if signed < 0m then -signed else signed
                        let dto : ExpenseDto = { Amount=value; Currency=field c.Currency options.DefaultCurrency; Category=field c.Category options.DefaultCategory
                                                 Merchant=field c.Merchant "Unknown"; Description=field c.Description ""; Date=date }
                        match Validation.validateExpense dto with
                        | Ok normalized -> { RowNumber=rowNumber; Status="ready"; Expense=Some normalized; Errors=[] }
                        | Error errors -> invalid errors
                | _ -> invalid ["Date or amount does not match the selected format."])
        { Rows=rows; TotalRows=rows.Length; Headers=headers }
