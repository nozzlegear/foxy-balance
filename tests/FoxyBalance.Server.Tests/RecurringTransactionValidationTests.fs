module FoxyBalance.Server.Tests.RecurringTransactionValidationTests

open System
open Xunit
open FoxyBalance.Database.Models
open FoxyBalance.Server.Models.RequestModels

let private req (endDate: string option) : EditRecurringTransactionRequest =
    { Name = "Rent"
      Amount = "100"
      ScheduleType = Some "interval"
      WeekOfMonth = None
      DayOfWeek = None
      DayOfMonth = None
      ApplyDate = None
      ByIntervalCount = Some "1"
      ByIntervalUnit = Some "month"
      ByIntervalStartDate = Some "2026-01-01"
      ByIntervalEndDate = endDate
      Type = Some "bill" }

let private today = DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero)

let private intervalEnd (result: Result<PartialRecurringTransaction, string>) =
    match result with
    | Ok partial ->
        match partial.Schedule with
        | ScheduleType.ByInterval s -> s.EndDate
        | _ -> failwith "Expected ByInterval"
    | Error e -> failwith $"Expected Ok, got Error: {e}"

let private errorMessage (result: Result<PartialRecurringTransaction, string>) =
    match result with
    | Error msg -> msg
    | Ok _ -> failwith "Expected Error"

[<Fact>]
let ``Validate accepts a future end date on create`` () =
    EditRecurringTransactionRequest.Validate (req (Some "2026-12-31")) None today
    |> intervalEnd
    |> fun e -> Assert.Equal(Some (DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero)), e)

[<Fact>]
let ``Validate rejects a past end date on create`` () =
    EditRecurringTransactionRequest.Validate (req (Some "2026-06-14")) None today
    |> errorMessage
    |> fun m -> Assert.Equal("Interval end date must be in the future.", m)

[<Fact>]
let ``Validate rejects an end date equal to the start date`` () =
    EditRecurringTransactionRequest.Validate (req (Some "2026-01-01")) None today
    |> errorMessage
    |> fun m -> Assert.Equal("Interval end date must be after the start date.", m)

[<Fact>]
let ``Validate rejects an end date before the start date`` () =
    EditRecurringTransactionRequest.Validate (req (Some "2025-12-31")) None today
    |> errorMessage
    |> fun m -> Assert.Equal("Interval end date must be after the start date.", m)

[<Fact>]
let ``Validate rejects an unparseable end date`` () =
    EditRecurringTransactionRequest.Validate (req (Some "not-a-date")) None today
    |> errorMessage
    |> fun m -> Assert.Equal("Interval end date must be a valid date (yyyy-MM-dd).", m)

[<Fact>]
let ``Validate preserves an unchanged past end date on an ended RT`` () =
    let past = DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)
    EditRecurringTransactionRequest.Validate (req (Some "2026-03-01")) (Some past) today
    |> intervalEnd
    |> fun e -> Assert.Equal(Some past, e)

[<Fact>]
let ``Validate rejects changing to a different past end date`` () =
    let past = DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)
    EditRecurringTransactionRequest.Validate (req (Some "2026-03-02")) (Some past) today
    |> errorMessage
    |> fun m -> Assert.Equal("Interval end date must be in the future.", m)

[<Fact>]
let ``Validate allows clearing the end date on an ended RT`` () =
    let past = DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)
    EditRecurringTransactionRequest.Validate (req None) (Some past) today
    |> intervalEnd
    |> fun e -> Assert.Equal(None, e)
