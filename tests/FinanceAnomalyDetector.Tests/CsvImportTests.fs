module CsvImportTests

open System.IO
open System
open Xunit
open FinanceAnomalyDetector

let private parse (csv: string) =
    use reader = new StringReader(csv)
    CsvImport.parseCsv reader

[<Fact>]
let ``well-formed rows are parsed`` () =
    let result = parse """Date,Amount,Currency,Category,Merchant,Description
2026-05-03,100.50,USD,Groceries,Walmart,Weekly
2026-05-04,20,EUR,Food,KFC,Lunch"""
    Assert.Equal(2, result.Valid.Length)
    Assert.Equal(0, result.Skipped)
    Assert.Empty(result.Errors)

[<Fact>]
let ``headers are matched case-insensitively`` () =
    let result = parse """date,amount,currency,category,merchant,description
2026-05-03,10,USD,Food,KFC,x"""
    Assert.Equal(1, result.Valid.Length)

[<Fact>]
let ``bad rows are skipped with row-numbered errors`` () =
    let result = parse """Date,Amount,Currency,Category,Merchant,Description
not-a-date,100,USD,Food,KFC,x
2026-05-03,abc,USD,Food,KFC,x
2026-05-04,10,USD,Food,KFC,ok"""
    Assert.Equal(1, result.Valid.Length)
    Assert.Equal(2, result.Skipped)
    Assert.Contains(result.Errors, fun e -> e.StartsWith "Row 2")
    Assert.Contains(result.Errors, fun e -> e.StartsWith "Row 3")

[<Fact>]
let ``missing optional fields get defaults`` () =
    let result = parse """Date,Amount,Currency,Category,Merchant,Description
2026-05-03,10,,,,"""
    let dto = Assert.Single(result.Valid)
    Assert.Equal("USD", dto.Currency)
    Assert.Equal("Unknown", dto.Category)
    Assert.Equal("Unknown", dto.Merchant)

[<Fact>]
let ``negative amounts fail validation and are skipped`` () =
    let result = parse """Date,Amount,Currency,Category,Merchant,Description
2026-05-03,-10,USD,Food,KFC,x"""
    Assert.Equal(0, result.Valid.Length)
    Assert.Equal(1, result.Skipped)

let bankOptions : CsvOptions =
    { Columns={Date=0;Amount=1;Currency=2;Category=3;Merchant=4;Description=5}
      Delimiter="auto";DateFormat="iso";DecimalSeparator=".";ExpenseSign="positive";DefaultCurrency="RON";DefaultCategory="Imported" }

let parseBank options text =
    use reader = new StringReader(text)
    BankCsv.parse options reader

[<Fact>]
let ``semicolon bank CSV uses explicit decimal and day first dates`` () =
    let result = parseBank {bankOptions with DecimalSeparator=","; DateFormat="dd/MM/yyyy"; ExpenseSign="negative"} "Date;Amount;Currency;Category;Merchant;Description\n03/11/2026;-1.234,56;ron;;Shop;debit\n04/11/2026;500,00;RON;;Salary;credit"
    Assert.Equal(2,result.TotalRows)
    Assert.Equal(Some 1234.56m,result.Rows[0].Expense |> Option.map (fun e -> e.Amount))
    Assert.Equal("ignored",result.Rows[1].Status)
    Assert.Equal("RON",result.Rows[0].Expense.Value.Currency)

[<Theory>]
[<InlineData("1,2")>]
[<InlineData("1,23.50")>]
[<InlineData("1e3")>]
[<InlineData("NaN")>]
[<InlineData("100000000")>]
[<InlineData("-79228162514264337593543950335")>]
let ``ambiguous malformed and extreme numbers are invalid`` value =
    let result = parseBank {bankOptions with Delimiter=";"} ("Date;Amount;Currency;Category;Merchant;Description\n2026-11-03;" + value + ";RON;Food;Shop;x")
    Assert.Equal("invalid",result.Rows.Head.Status)

[<Fact>]
let ``mapping supports arbitrary header order and missing optional columns`` () =
    let options = {bankOptions with Columns={Date=2;Amount=1;Currency= -1;Category= -1;Merchant=0;Description= -1}}
    let result = parseBank options "Payee,Value,Booked\nCafe,12.50,2026-11-03"
    let row = result.Rows.Head.Expense.Value
    Assert.Equal("Cafe",row.Merchant)
    Assert.Equal("Imported",row.Category)
    Assert.Equal("RON",row.Currency)

[<Fact>]
let ``mapping rejects repeated or nonexistent indices`` () =
    for columns in [{bankOptions.Columns with Amount=0};{bankOptions.Columns with Date= -1};{bankOptions.Columns with Merchant=30}] do
        Assert.Throws<ArgumentException>(fun () -> parseBank {bankOptions with Columns=columns} "Date,Amount\n2026-11-03,10" |> ignore) |> ignore

[<Fact>]
let ``inspection detects tabs and preserves quoted multiline fields`` () =
    use reader = new StringReader("Date\tAmount\tMerchant\n2026-11-03\t12\t\"Cafe\nBistro\"")
    let result = BankCsv.inspect "auto" reader
    Assert.Equal("\t",result.Delimiter)
    Assert.Equal(1,result.TotalRows)
    Assert.Equal("Cafe\nBistro",result.Sample[0][2])

[<Fact>]
let ``oversized rows and fields never become a partial import`` () =
    let oversized = "Date,Amount\n" + String.replicate 10001 "2026-11-03,10\n"
    Assert.Throws<ArgumentException>(fun () -> parseBank bankOptions oversized |> ignore) |> ignore
    use reader = new StringReader("Date,Amount\n2026-11-03," + String.replicate 3000 "1")
    Assert.ThrowsAny<CsvHelper.CsvHelperException>(fun () -> BankCsv.inspect "auto" reader |> ignore) |> ignore

[<Fact>]
let ``ISO exports retain transaction time and BOM is accepted`` () =
    let result = parseBank bankOptions "\uFEFFDate,Amount,Currency,Category,Merchant,Description\n2026-11-03T12:45:00,10,EUR,Food,Cafe,x"
    Assert.Equal(12,result.Rows.Head.Expense.Value.Date.Hour)
