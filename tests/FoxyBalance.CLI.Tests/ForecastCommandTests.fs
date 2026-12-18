namespace FoxyBalance.CLI.Tests

open FoxyBalance.CLI.Commands
open Xunit
open Faqt
open Faqt.Operators

/// Tests for the `forecast view --temp` spec parser and tmp JSON builder.
type ForecastCommandTests() =

    [<Fact>]
    let ``parseTempSpec parses a week schedule`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=120,type=bill,week=2,day=5"

        match result with
        | Ok spec ->
            %spec.Name.Should().Be("Gym")
            %spec.Amount.Should().Be(120m)
            %spec.Type.Should().Be("bill")
            %spec.Week.Should().Be(Some 2)
            %spec.Day.Should().Be(Some 5)
            %spec.Date.Should().Be(None)
            %spec.IntervalCount.Should().Be(None)
        | Error e -> Assert.Fail($"Expected Ok, got Error: {e}")

    [<Fact>]
    let ``parseTempSpec parses a date schedule with default type`` () =
        let result = Forecast.parseTempSpec "name=Phone,amount=50,date=15"

        match result with
        | Ok spec ->
            %spec.Type.Should().Be("bill")
            %spec.Date.Should().Be(Some 15)
            %spec.Week.Should().Be(None)
        | Error e -> Assert.Fail($"Expected Ok, got Error: {e}")

    [<Fact>]
    let ``parseTempSpec parses an interval schedule with start`` () =
        let result = Forecast.parseTempSpec "name=Contract,amount=2000,type=income,every=2,unit=week,start=2027-01-01"

        match result with
        | Ok spec ->
            %spec.Type.Should().Be("income")
            %spec.IntervalCount.Should().Be(Some 2)
            %spec.IntervalUnit.Should().Be(Some "week")
            %spec.IntervalStart.Should().Be(Some "2027-01-01")
        | Error e -> Assert.Fail($"Expected Ok, got Error: {e}")

    [<Fact>]
    let ``parseTempSpec parses an interval schedule without start`` () =
        let result = Forecast.parseTempSpec "name=Contract,amount=2000,every=1,unit=month"

        match result with
        | Ok spec ->
            %spec.IntervalCount.Should().Be(Some 1)
            %spec.IntervalUnit.Should().Be(Some "month")
            %spec.IntervalStart.Should().Be(None)
        | Error e -> Assert.Fail($"Expected Ok, got Error: {e}")

    [<Fact>]
    let ``parseTempSpec parses an interval schedule with an end date`` () =
        let result =
            Forecast.parseTempSpec "name=Contract,amount=2000,every=2,unit=week,start=2027-01-01,end=2027-06-30"

        match result with
        | Ok spec ->
            %spec.IntervalStart.Should().Be(Some "2027-01-01")
            %spec.IntervalEnd.Should().Be(Some "2027-06-30")
        | Error e -> Assert.Fail($"Expected Ok, got Error: {e}")

    [<Fact>]
    let ``parseTempSpec ignores start for non-interval schedules`` () =
        // start= without every=/unit= is ignored (web's ignore-irrelevant-fields pattern).
        let result = Forecast.parseTempSpec "name=Phone,amount=50,date=15,start=2027-01-01"

        match result with
        | Ok spec ->
            %spec.Date.Should().Be(Some 15)
            %spec.IntervalStart.Should().Be(None)
        | Error e -> Assert.Fail($"Expected Ok, got Error: {e}")

    [<Fact>]
    let ``parseTempSpec rejects missing name`` () =
        let result = Forecast.parseTempSpec "amount=50,date=15"
        %result.Should().Be(Error "Temp item is missing required key 'name'.")

    [<Fact>]
    let ``parseTempSpec rejects missing amount`` () =
        let result = Forecast.parseTempSpec "name=Gym,date=15"
        %result.Should().Be(Error "Temp item is missing required key 'amount'.")

    [<Fact>]
    let ``parseTempSpec rejects unparseable amount`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=abc,date=15"
        %result.Should().Be(Error "Temp item key 'amount' must be a number (got 'abc').")

    [<Fact>]
    let ``parseTempSpec rejects invalid type`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50,type=bogus,date=15"
        %result.Should().Be(Error "Temp item key 'type' must be 'bill' or 'income' (got 'bogus').")

    [<Fact>]
    let ``parseTempSpec rejects missing schedule`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50"
        %result.IsError.Should().BeTrue()

    [<Fact>]
    let ``parseTempSpec rejects multiple schedules`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50,date=15,every=2,unit=week"
        %result.IsError.Should().BeTrue()

    [<Fact>]
    let ``parseTempSpec rejects week out of range`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50,week=5,day=1"
        %result.Should().Be(Error "Temp item key 'week' must be between 1 and 4.")

    [<Fact>]
    let ``parseTempSpec rejects day out of range`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50,week=2,day=9"
        %result.Should().Be(Error "Temp item key 'day' must be between 0 (Sunday) and 6 (Saturday).")

    [<Fact>]
    let ``parseTempSpec rejects date out of range`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50,date=32"
        %result.Should().Be(Error "Temp item key 'date' must be between 1 and 31.")

    [<Fact>]
    let ``parseTempSpec rejects non-positive interval count`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50,every=0,unit=day"
        %result.Should().Be(Error "Temp item key 'every' must be a positive integer.")

    [<Fact>]
    let ``parseTempSpec rejects invalid interval unit`` () =
        let result = Forecast.parseTempSpec "name=Gym,amount=50,every=2,unit=year"
        %result.Should().Be(Error "Temp item key 'unit' must be 'day', 'week', or 'month' (got 'year').")

    [<Fact>]
    let ``buildTempJson returns None for no specs`` () =
        %(Forecast.buildTempJson []).Should().Be(Ok None)

    [<Fact>]
    let ``buildTempJson serializes multiple specs to tmp JSON`` () =
        let result =
            Forecast.buildTempJson
                [ "name=Gym,amount=120,type=bill,week=2,day=5"
                  "name=Contract,amount=2000,type=income,every=2,unit=week,start=2027-01-01,end=2027-06-30" ]

        match result with
        | Ok (Some json) ->
            %json.Should().Contain("\"Name\":\"Gym\"")
            %json.Should().Contain("\"Week\":2")
            %json.Should().Contain("\"Day\":5")
            %json.Should().Contain("\"Name\":\"Contract\"")
            %json.Should().Contain("\"IntervalCount\":2")
            %json.Should().Contain("\"IntervalStart\":\"2027-01-01\"")
            %json.Should().Contain("\"IntervalEnd\":\"2027-06-30\"")
        | other -> Assert.Fail($"Expected Ok (Some json), got {other}")


    [<Fact>]
    let ``buildTempJson propagates the first parse error`` () =
        let result = Forecast.buildTempJson [ "name=Gym,amount=50,date=15"; "amount=10,date=1" ]
        %result.Should().Be(Error "Temp item is missing required key 'name'.")
