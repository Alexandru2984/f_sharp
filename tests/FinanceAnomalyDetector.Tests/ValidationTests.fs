module ValidationTests

open System
open Xunit
open FinanceAnomalyDetector
open TestHelpers

[<Fact>]
let ``valid amounts are accepted`` () =
    Assert.True(Validation.isValidAmount 0.01m)
    Assert.True(Validation.isValidAmount 99999999m)

[<Fact>]
let ``zero, negative and absurd amounts are rejected`` () =
    Assert.False(Validation.isValidAmount 0m)
    Assert.False(Validation.isValidAmount -5m)
    Assert.False(Validation.isValidAmount 100000000m)

[<Fact>]
let ``a well-formed expense passes validation`` () =
    let dto = mkDto 12.5m "Food" "KFC" DateTime.UtcNow
    match Validation.validateExpense dto with
    | Ok _ -> ()
    | Error errs -> failwithf "expected Ok, got %A" errs

[<Fact>]
let ``blank currency, category and merchant are each reported`` () =
    let dto = { mkDto 12.5m "" "" DateTime.UtcNow with Currency = " " }
    match Validation.validateExpense dto with
    | Ok _ -> failwith "expected Error"
    | Error errs -> Assert.Equal(3, errs.Length)

[<Fact>]
let ``overlong fields are rejected`` () =
    let dto = mkDto 10m (String.replicate 101 "a") "M" DateTime.UtcNow
    match Validation.validateExpense dto with
    | Ok _ -> failwith "expected Error"
    | Error errs -> Assert.Contains(errs, fun (e: string) -> e.Contains "Category")

[<Fact>]
let ``password policy enforces length bounds`` () =
    match Validation.validatePassword (String.replicate (Validation.MinPasswordLength - 1) "x") with
    | Error _ -> ()
    | Ok _ -> failwith "expected Error for short password"
    match Validation.validatePassword (String.replicate 129 "x") with
    | Error _ -> ()
    | Ok _ -> failwith "expected Error for overlong password"
    match Validation.validatePassword (String.replicate Validation.MinPasswordLength "x") with
    | Ok () -> ()
    | Error e -> failwithf "expected Ok, got %A" e

[<Fact>]
let ``overlong description is rejected`` () =
    let dto = { mkDto 10m "Food" "KFC" DateTime.UtcNow with Description = String.replicate 501 "a" }
    match Validation.validateExpense dto with
    | Ok _ -> failwith "expected Error for long description"
    | Error errs -> Assert.Contains(errs, fun (e: string) -> e.Contains "Description")

[<Fact>]
let ``usernames must be 3-50 chars from the safe alphabet`` () =
    match Validation.validateRegistration "ab" "validpassword" with
    | Error _ -> ()
    | Ok _ -> failwith "expected Error for short username"
    match Validation.validateRegistration "has spaces" "validpassword" with
    | Error _ -> ()
    | Ok _ -> failwith "expected Error for spaces"
    match Validation.validateRegistration "<script>" "validpassword" with
    | Error _ -> ()
    | Ok _ -> failwith "expected Error for symbols"
    match Validation.validateRegistration "good.user-name_1" "validpassword" with
    | Ok () -> ()
    | Error e -> failwithf "expected Ok, got %A" e

[<Fact>]
let ``password limits count UTF8 bytes and handle null`` () =
    Assert.True(Result.isError (Validation.validatePassword (String.replicate 37 "é")))
    Assert.True(Result.isOk (Validation.validatePassword (String.replicate 36 "é")))
    Assert.True(Result.isError (Validation.validatePassword null))
    Assert.False(Validation.validLogin { Username = "valid"; Password = null })
    Assert.False(Validation.validLogin { Username = null; Password = "password" })

[<Fact>]
let ``expenses normalize currencies and reject dangerous dates`` () =
    let dto = { mkDto 12m " Food " " Shop " DateTime.UtcNow with Currency = " ron " }
    match Validation.validateExpense dto with
    | Ok valid -> Assert.Equal("RON",valid.Currency); Assert.Equal("Food",valid.Category)
    | Error errors -> failwithf "%A" errors
    Assert.True(Result.isError (Validation.validateExpense { dto with Date = DateTime.MinValue }))
    Assert.True(Result.isError (Validation.validateExpense { dto with Currency = "<x>" }))
