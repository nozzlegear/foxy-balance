module FoxyBalance.Server.Tests.BillViewsTests

open System
open Xunit
open Giraffe.ViewEngine
open FoxyBalance.Database.Models
open FoxyBalance.Server.Models.ViewModels
open FoxyBalance.Server.Views

let private render (node: XmlNode) = RenderView.AsString.htmlNode node

let private intervalBill (id: int64) (startDate: DateTimeOffset) (endDate: DateTimeOffset option) (active: bool) : RecurringTransaction =
    { Id = id
      Name = "Interval Bill"
      Amount = 100M
      Schedule = ScheduleType.ByInterval { Count = 1; Unit = IntervalUnit.Day; StartDate = startDate; EndDate = endDate }
      Type = RecurringTransactionType.Bill
      DateCreated = startDate
      LastAppliedDate = None
      Active = active }

let private utcDate (d: DateTimeOffset) = DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, TimeSpan.Zero)

[<Fact>]
let ``listBillsPage shows Ended (wins over Paused) and hides the toggle for an ended RT`` () =
    let now = DateTimeOffset.UtcNow
    let bill = intervalBill 1L (utcDate now |> fun d -> d.AddDays(-30.0)) (Some (utcDate now |> fun d -> d.AddDays(-5.0))) false
    let html = render (Bills.listBillsPage { Bills = [ bill ]; Net = 0M; Income = 0M; BillsTotal = 0M; MonthLabel = "January 2027" })

    Assert.Contains("Ended", html)
    Assert.DoesNotContain("Paused", html)
    Assert.DoesNotContain("/recurring/1/toggle", html)
    Assert.Contains(" until ", html)

[<Fact>]
let ``listBillsPage shows Active and the toggle for a non-ended RT`` () =
    let now = DateTimeOffset.UtcNow
    let bill = intervalBill 2L (utcDate now) None true
    let html = render (Bills.listBillsPage { Bills = [ bill ]; Net = 0M; Income = 0M; BillsTotal = 0M; MonthLabel = "January 2027" })

    Assert.Contains("Active", html)
    Assert.Contains("/recurring/2/toggle", html)

[<Fact>]
let ``createOrEditBillPage renders an end-date input with inclusive help text`` () =
    let future = DateTimeOffset.UtcNow.AddDays(30.0).ToString("yyyy-MM-dd")
    let vm =
        { EditRecurringBillViewModel.Default with
            ScheduleType = "interval"
            ByIntervalCount = "1"
            ByIntervalUnit = "month"
            ByIntervalStartDate = "2026-01-01"
            ByIntervalEndDate = future }
    let html = render (Bills.createOrEditBillPage (NewBill vm))

    Assert.Contains("name=\"byIntervalEndDate\"", html)
    Assert.Contains("inclusive", html)
    Assert.DoesNotContain("has ended", html)

[<Fact>]
let ``createOrEditBillPage warns when the stored end date has passed`` () =
    let past = DateTimeOffset.UtcNow.AddDays(-5.0).ToString("yyyy-MM-dd")
    let vm =
        { EditRecurringBillViewModel.Default with
            ScheduleType = "interval"
            ByIntervalCount = "1"
            ByIntervalUnit = "month"
            ByIntervalStartDate = "2026-01-01"
            ByIntervalEndDate = past }
    let html = render (Bills.createOrEditBillPage (NewBill vm))

    Assert.Contains("notification is-warning", html)
    Assert.Contains("ended on", html)

[<Fact>]
let ``FromExistingTransaction prefills the interval end date`` () =
    let start = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
    let ``end`` = DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero)
    let vm = EditRecurringBillViewModel.FromExistingTransaction (intervalBill 3L start (Some ``end``) true)

    Assert.Equal("2026-12-31", vm.ByIntervalEndDate)
