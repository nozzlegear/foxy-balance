namespace FoxyBalance.Database.Tests

open System
open Faqt
open Faqt.Operators
open FoxyBalance.Database
open FoxyBalance.Database.Interfaces
open FoxyBalance.Database.Models
open FoxyBalance.Database.Tests.Domain
open Npgsql
open Xunit

[<Collection("RecurringTransactionDatabase")>]
type RecurringTransactionDatabaseTests(fixture: DbContainerFixture) =
    let database: IRecurringTransactionDatabase = RecurringTransactionDatabase(TestDatabaseOptions fixture)
    let userDatabase: IUserDatabase = UserDatabase(TestDatabaseOptions fixture)
    let bogus = Bogus.Faker()

    let createUser () =
        userDatabase.CreateAsync { EmailAddress = bogus.Internet.Email(); HashedPassword = bogus.Internet.Password() }

    [<Fact>]
    member _.``CreateAsync should create a recurring transaction``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Electric Bill"
                  Amount = 125.50M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = SecondWeek
                 ; DayOfWeek = DayOfWeek.Wednesday }
                  Type = RecurringTransactionType.Bill }

            // Act
            let! result = database.CreateAsync(user.Id, partialBill)

            // Assert
            %result.Id.Should().BeGreaterThan(0L)
            %result.Name.Should().Be(partialBill.Name)
            %result.Amount.Should().Be(partialBill.Amount)
            %result.Schedule.Should().Be(partialBill.Schedule)
            %result.Schedule.Should().Be(partialBill.Schedule)
            %result.Active.Should().BeTrue()
            %result.LastAppliedDate.Should().BeNone()
            %result.DateCreated.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds 5L)
        }

    [<Theory>]
    [<CombinatorialData>]
    member _.``CreateAsync should handle all schedule type combinations``(weekNumber: int, dayNumber: int) =
        task {
            if weekNumber < 1 || weekNumber > 4 || dayNumber < 0 || dayNumber > 6 then
                () // Skip invalid combinations
            else
                // Setup
                let! user = createUser ()
                let week = WeekOfMonth.FromInt(weekNumber)
                let day = enum<DayOfWeek>(dayNumber)

                let partialBill: PartialRecurringTransaction =
                    { Name = $"Bill {weekNumber}-{dayNumber}"
                      Amount = decimal (weekNumber * 10 + dayNumber)
                      Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = week; DayOfWeek = day }
                      Type = RecurringTransactionType.Bill }

                // Act
                let! result = database.CreateAsync(user.Id, partialBill)

                // Assert
                %result.Schedule.Should().Be(ScheduleType.ByWeekOfMonth { WeekOfMonth = week; DayOfWeek = day })
                %result.Schedule.Should().Be(ScheduleType.ByWeekOfMonth { WeekOfMonth = week; DayOfWeek = day })
        }

    [<Theory>]
    [<CombinatorialData>]
    member _.``ByInterval schedules round-trip through create/get/update``([<CombinatorialValues(1, 2, 7)>] count: int, [<CombinatorialValues("day", "week", "month")>] unitStr: string) =
        task {
            let unit =
                match unitStr with
                | "day" -> IntervalUnit.Day
                | "week" -> IntervalUnit.Week
                | "month" -> IntervalUnit.Month
                | _ -> failwith "bad unit"

            let! user = createUser ()
            let partial: PartialRecurringTransaction =
                { Name = $"Interval {count} {unitStr}"
                  Amount = 42.50M
                  Schedule = ScheduleType.ByInterval { Count = count; Unit = unit; StartDate = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero); EndDate = None }
                  Type = RecurringTransactionType.Bill }

            // Create then read back
            let! created = database.CreateAsync(user.Id, partial)
            %created.Schedule.Should().Be(partial.Schedule)

            let! fetched = database.GetAsync(user.Id, created.Id)
            match fetched with
            | Some rt -> %rt.Schedule.Should().Be(partial.Schedule)
            | None -> failwith "expected recurring transaction to exist"

            // Update to a different interval and read back
            let updatedSchedule = ScheduleType.ByInterval { Count = count + 1; Unit = unit; StartDate = DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero); EndDate = Some (DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)) }
            let! updated = database.UpdateAsync(user.Id, created.Id, { partial with Schedule = updatedSchedule })
            %updated.Schedule.Should().Be(updatedSchedule)

            let! refetched = database.GetAsync(user.Id, created.Id)
            match refetched with
            | Some rt -> %rt.Schedule.Should().Be(updatedSchedule)
            | None -> failwith "expected recurring transaction to exist after update"
        }

    [<Fact>]
    member _.``CreateAsync should fail if the user does not exist``() =
        task {
            // Setup
            let partialBill: PartialRecurringTransaction =
                { Name = "Invalid Bill"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }
            let userId = -1

            // Act
            let act () =
                database.CreateAsync(userId, partialBill)
                |> Async.AwaitTask
                |> Async.RunSynchronously

            // Assert
            %act.Should().ThrowInner<PostgresException, _>()
                 .Whose
                 .Message.Should().Contain("violates foreign key constraint")
        }

    [<Fact>]
    member _.``GetAsync should return the bill when it exists``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Water Bill"
                  Amount = 45.75M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = ThirdWeek
                 ; DayOfWeek = DayOfWeek.Friday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // Act
            let! result = database.GetAsync(user.Id, created.Id)

            // Assert
            %result.Should().BeSome()
            let bill = result.Value
            %bill.Id.Should().Be(created.Id)
            %bill.Name.Should().Be(partialBill.Name)
            %bill.Amount.Should().Be(partialBill.Amount)
            %bill.Schedule.Should().Be(partialBill.Schedule)
            %bill.Schedule.Should().Be(partialBill.Schedule)
        }

    [<Fact>]
    member _.``GetAsync should return None when the bill does not exist``() =
        task {
            // Setup
            let! user = createUser ()
            let nonExistentId = 999999L

            // Act
            let! result = database.GetAsync(user.Id, nonExistentId)

            // Assert
            %result.Should().BeNone()
        }

    [<Fact>]
    member _.``GetAsync should return None when the bill belongs to a different user``() =
        task {
            // Setup
            let! user1 = createUser ()
            let! user2 = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "User 1 Bill"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user1.Id, partialBill)

            // Act
            let! result = database.GetAsync(user2.Id, created.Id)

            // Assert
            %result.Should().BeNone()
        }

    [<Fact>]
    member _.``ListAsync should return all bills for a user``() =
        task {
            // Setup
            let! user = createUser ()
            let bills = [1..5] |> List.map (fun i ->
                { Name = $"Bill {i}"
                  Amount = decimal (i * 10)
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = WeekOfMonth.FromInt((i % 4) + 1); DayOfWeek = enum<DayOfWeek>(i % 7) }
                  Type = RecurringTransactionType.Bill })

            for bill in bills do
                let! _ = database.CreateAsync(user.Id, bill)
                ()

            // Act
            let! result = database.ListAsync(user.Id, false)

            // Assert
            %result.Should().HaveLength(5)
        }

    [<Fact>]
    member _.``ListAsync should filter active bills only``() =
        task {
            // Setup
            let! user = createUser ()

            // Create active bills
            for i in 1..3 do
                let bill = { Name = $"Active {i}"; Amount = decimal i; Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek; DayOfWeek = DayOfWeek.Monday }; Type = RecurringTransactionType.Bill }
                let! _ = database.CreateAsync(user.Id, bill)
                ()

            // Create and pause some bills
            for i in 1..2 do
                let bill = { Name = $"Paused {i}"; Amount = decimal i; Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = SecondWeek; DayOfWeek = DayOfWeek.Tuesday }; Type = RecurringTransactionType.Bill }
                let! created = database.CreateAsync(user.Id, bill)
                do! database.SetActiveAsync(user.Id, created.Id, false)

            // Act
            let! activeOnly = database.ListAsync(user.Id, true)
            let! allBills = database.ListAsync(user.Id, false)

            // Assert
            %activeOnly.Should().HaveLength(3)
            %allBills.Should().HaveLength(5)
        }

    [<Fact>]
    member _.``ListAsync should return bills sorted by name``() =
        task {
            // Setup
            let! user = createUser ()
            let billNames = ["Zebra Bill"; "Apple Bill"; "Maple Bill"]

            for name in billNames do
                let bill = { Name = name; Amount = 50M; Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek; DayOfWeek = DayOfWeek.Monday }; Type = RecurringTransactionType.Bill }
                let! _ = database.CreateAsync(user.Id, bill)
                ()

            // Act
            let! result = database.ListAsync(user.Id, false)

            // Assert
            let names = result |> Seq.map (_.Name) |> Seq.toList
            %names.Should().Be(["Apple Bill"; "Maple Bill"; "Zebra Bill"])
        }

    [<Fact>]
    member _.``ListAsync should not return bills from other users``() =
        task {
            // Setup
            let! user1 = createUser ()
            let! user2 = createUser ()

            // Create bills for user1
            for i in 1..3 do
                let bill = { Name = $"User1 Bill {i}"; Amount = decimal i; Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek; DayOfWeek = DayOfWeek.Monday }; Type = RecurringTransactionType.Bill }
                let! _ = database.CreateAsync(user1.Id, bill)
                ()

            // Create bills for user2
            for i in 1..2 do
                let bill = { Name = $"User2 Bill {i}"; Amount = decimal i; Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = SecondWeek; DayOfWeek = DayOfWeek.Tuesday }; Type = RecurringTransactionType.Bill }
                let! _ = database.CreateAsync(user2.Id, bill)
                ()

            // Act
            let! user1Bills = database.ListAsync(user1.Id, false)
            let! user2Bills = database.ListAsync(user2.Id, false)

            // Assert
            %user1Bills.Should().HaveLength(3)
            %user2Bills.Should().HaveLength(2)
        }

    [<Fact>]
    member _.``UpdateAsync should update the bill``() =
        task {
            // Setup
            let! user = createUser ()
            let originalBill: PartialRecurringTransaction =
                { Name = "Original Name"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, originalBill)

            let updatedBill: PartialRecurringTransaction =
                { Name = "Updated Name"
                  Amount = 200M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FourthWeek
                 ; DayOfWeek = DayOfWeek.Saturday }
                  Type = RecurringTransactionType.Bill }

            // Act
            let! result = database.UpdateAsync(user.Id, created.Id, updatedBill)

            // Assert
            %result.Id.Should().Be(created.Id)
            %result.Name.Should().Be(updatedBill.Name)
            %result.Amount.Should().Be(updatedBill.Amount)
            %result.Schedule.Should().Be(ScheduleType.ByWeekOfMonth { WeekOfMonth = FourthWeek; DayOfWeek = DayOfWeek.Saturday })
            %result.Schedule.Should().Be(ScheduleType.ByWeekOfMonth { WeekOfMonth = FourthWeek; DayOfWeek = DayOfWeek.Saturday })
        }

    [<Fact>]
    member _.``UpdateAsync should preserve DateCreated, LastAppliedDate, and Active status``() =
        task {
            // Setup
            let! user = createUser ()
            let originalBill: PartialRecurringTransaction =
                { Name = "Original"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, originalBill)

            // Update LastAppliedDate and Active status
            let appliedDate = DateTimeOffset.UtcNow.AddDays(-5.0)
            do! database.UpdateLastAppliedDateAsync(user.Id, created.Id, appliedDate)
            do! database.SetActiveAsync(user.Id, created.Id, false)

            let updatedBill: PartialRecurringTransaction =
                { Name = "Updated"
                  Amount = 200M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = SecondWeek
                 ; DayOfWeek = DayOfWeek.Tuesday }
                  Type = RecurringTransactionType.Bill }

            // Act
            let! result = database.UpdateAsync(user.Id, created.Id, updatedBill)

            // Assert
            %result.DateCreated.Should().BeCloseTo(created.DateCreated, TimeSpan.FromSeconds 1L)
            %result.LastAppliedDate.Should().BeSome()
            %result.LastAppliedDate.Value.Should().BeCloseTo(appliedDate, TimeSpan.FromSeconds 1L)
            %result.Active.Should().BeFalse()
        }

    [<Fact>]
    member _.``UpdateLastAppliedDateAsync should update the last applied date``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Test Bill"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)
            let appliedDate = DateTimeOffset.UtcNow.AddDays(-3.0)

            // Act
            do! database.UpdateLastAppliedDateAsync(user.Id, created.Id, appliedDate)

            // Assert
            let! updated = database.GetAsync(user.Id, created.Id)
            %updated.Should().BeSome()
            %updated.Value.LastAppliedDate.Should().BeSome()
            %updated.Value.LastAppliedDate.Value.Should().BeCloseTo(appliedDate, TimeSpan.FromSeconds 1L)
        }

    [<Fact>]
    member _.``SetActiveAsync should pause and resume bills``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Test Bill"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // Act - Pause the bill
            do! database.SetActiveAsync(user.Id, created.Id, false)
            let! paused = database.GetAsync(user.Id, created.Id)

            // Act - Resume the bill
            do! database.SetActiveAsync(user.Id, created.Id, true)
            let! resumed = database.GetAsync(user.Id, created.Id)

            // Assert
            %paused.Should().BeSome()
            %paused.Value.Active.Should().BeFalse()
            %resumed.Should().BeSome()
            %resumed.Value.Active.Should().BeTrue()
        }

    [<Fact>]
    member _.``DeleteAsync should delete the bill``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Test Bill"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // Act
            do! database.DeleteAsync(user.Id, created.Id)

            // Assert
            let! result = database.GetAsync(user.Id, created.Id)
            %result.Should().BeNone()
        }

    [<Fact>]
    member _.``DeleteAsync should not delete bills from other users``() =
        task {
            // Setup
            let! user1 = createUser ()
            let! user2 = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "User 1 Bill"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user1.Id, partialBill)

            // Act - Try to delete as user2
            do! database.DeleteAsync(user2.Id, created.Id)

            // Assert - Bill should still exist for user1
            let! result = database.GetAsync(user1.Id, created.Id)
            %result.Should().BeSome()
        }

    [<Fact>]
    member _.``GetRecurringTransactionsDueForApplicationAsync should return bills never applied``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Never Applied"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // Act
            let! results = database.GetRecurringTransactionsDueForApplicationAsync(DateTimeOffset.UtcNow)

            // Assert
            let resultsList = results |> Seq.toList
            %resultsList.Should().NotBeEmpty()

            let (userId, bill) = resultsList |> List.find (fun (_, b) -> b.Id = created.Id)
            %userId.Should().Be(user.Id)
            %bill.Name.Should().Be(partialBill.Name)
        }

    [<Fact>]
    member _.``GetRecurringTransactionsDueForApplicationAsync should return bills applied over a week ago``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Old Application"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // Set LastAppliedDate to 10 days ago
            let oldDate = DateTimeOffset.UtcNow.AddDays(-10.0)
            do! database.UpdateLastAppliedDateAsync(user.Id, created.Id, oldDate)

            // Act
            let! results = database.GetRecurringTransactionsDueForApplicationAsync(DateTimeOffset.UtcNow)

            // Assert
            let resultsList = results |> Seq.toList
            let matchingBill = resultsList |> List.tryFind (fun (_, b) -> b.Id = created.Id)
            %matchingBill.Should().BeSome()
        }

    [<Fact>]
    member _.``GetRecurringTransactionsDueForApplicationAsync should not return bills applied within the last week``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Recently Applied"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // Set LastAppliedDate to 3 days ago
            let recentDate = DateTimeOffset.UtcNow.AddDays(-3.0)
            do! database.UpdateLastAppliedDateAsync(user.Id, created.Id, recentDate)

            // Act
            let! results = database.GetRecurringTransactionsDueForApplicationAsync(DateTimeOffset.UtcNow)

            // Assert
            let resultsList = results |> Seq.toList
            let matchingBill = resultsList |> List.tryFind (fun (_, b) -> b.Id = created.Id)
            %matchingBill.Should().BeNone()
        }

    [<Fact>]
    member _.``GetRecurringTransactionsDueForApplicationAsync excludes ended interval bills``() =
        task {
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Ended Interval"
                  Amount = 100M
                  Schedule = ScheduleType.ByInterval
                                { Count = 1; Unit = IntervalUnit.Day
                                  StartDate = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                                  EndDate = Some (DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero)) }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // currentDate is after the inclusive end date → the bill has ended.
            let! results = database.GetRecurringTransactionsDueForApplicationAsync(DateTimeOffset(2026, 1, 20, 0, 0, 0, TimeSpan.Zero))

            let resultsList = results |> Seq.toList
            let matchingBill = resultsList |> List.tryFind (fun (_, b) -> b.Id = created.Id)
            %matchingBill.Should().BeNone()
        }

    [<Fact>]
    member _.``GetRecurringTransactionsDueForApplicationAsync includes interval bills ending on currentDate``() =
        task {
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Ends Today"
                  Amount = 100M
                  Schedule = ScheduleType.ByInterval
                                { Count = 1; Unit = IntervalUnit.Day
                                  StartDate = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                                  EndDate = Some (DateTimeOffset(2026, 1, 20, 0, 0, 0, TimeSpan.Zero)) }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)

            // Inclusive end date: currentDate equals the end date → still eligible.
            let! results = database.GetRecurringTransactionsDueForApplicationAsync(DateTimeOffset(2026, 1, 20, 0, 0, 0, TimeSpan.Zero))

            let resultsList = results |> Seq.toList
            let matchingBill = resultsList |> List.tryFind (fun (_, b) -> b.Id = created.Id)
            %matchingBill.Should().BeSome()
        }

    [<Fact>]
    member _.``GetRecurringTransactionsDueForApplicationAsync should not return inactive bills``() =
        task {
            // Setup
            let! user = createUser ()
            let partialBill: PartialRecurringTransaction =
                { Name = "Inactive Bill"
                  Amount = 100M
                 
                  Schedule = ScheduleType.ByWeekOfMonth { WeekOfMonth = FirstWeek
                 ; DayOfWeek = DayOfWeek.Monday }
                  Type = RecurringTransactionType.Bill }

            let! created = database.CreateAsync(user.Id, partialBill)
            do! database.SetActiveAsync(user.Id, created.Id, false)

            // Act
            let! results = database.GetRecurringTransactionsDueForApplicationAsync(DateTimeOffset.UtcNow)

            // Assert
            let resultsList = results |> Seq.toList
            let matchingBill = resultsList |> List.tryFind (fun (_, b) -> b.Id = created.Id)
            %matchingBill.Should().BeNone()
        }
