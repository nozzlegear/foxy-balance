namespace FoxyBalance.Server.Routes

open System
open Npgsql
open FoxyBalance.Database.Interfaces
open FoxyBalance.Server.Services
open Giraffe
open FoxyBalance.Server
open FoxyBalance.Database.Models
open FoxyBalance.Server.Models.RequestModels
open FoxyBalance.Server.Models.ViewModels
open Microsoft.Extensions.DependencyInjection

module Views = FoxyBalance.Server.Views.Bills

module Bills =
    let listBillsHandler : HttpHandler =
        RouteUtils.withSession(fun session next ctx -> task {
            let database = ctx.GetService<IRecurringTransactionDatabase>()
            let forecastService = ctx.GetService<ForecastService>()
            let! recurringTransactions = database.ListAsync(session.UserId, false)
            let now = DateTimeOffset.UtcNow
            let! totals = forecastService.CurrentMonthTotalsAsync(session.UserId, now)

            let model : RecurringBillsListViewModel =
                { Bills = recurringTransactions
                  Net = totals.Net
                  Income = totals.Income
                  BillsTotal = totals.Bills
                  MonthLabel = now.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture) }

            return! (Views.listBillsPage model |> htmlView) next ctx
        })

    let newBillHandler : HttpHandler =
        EditRecurringBillViewModel.Default
        |> NewBill
        |> Views.createOrEditBillPage
        |> htmlView

    let editBillHandler (billId : int64) : HttpHandler =
        RouteUtils.withSession (fun session next ctx -> task {
            let database = ctx.GetService<IRecurringTransactionDatabase>()

            match! database.GetAsync(session.UserId, billId) with
            | Some t ->
                let view =
                    (billId, EditRecurringBillViewModel.FromExistingTransaction t)
                    |> ExistingBill
                    |> Views.createOrEditBillPage
                    |> htmlView
                return! view next ctx
            | None ->
                return! (setStatusCode 404 >=> text "Not Found") next ctx
        })

    /// Build an EditRecurringBillViewModel from a failed request, preserving all submitted
    /// fields. Translates the APPLY_DATE_REQUIRED sentinel into a user-facing message that
    /// prompts the user to choose how to apply a potentially-invalid day (29-31).
    let private modelFromFailedRequest (request : EditRecurringTransactionRequest) (msg : string) : EditRecurringBillViewModel =
        let friendlyError =
            if msg = "APPLY_DATE_REQUIRED" then
                Some "The chosen day may not exist in every month. Choose how to apply it on months where it doesn't exist."
            else
                Some msg
        { Error = friendlyError
          Name = request.Name
          Amount = request.Amount
          ScheduleType = request.ScheduleType |> Option.defaultValue "week"
          WeekOfMonth = request.WeekOfMonth |> Option.defaultValue "1"
          DayOfWeek = request.DayOfWeek |> Option.defaultValue "0"
          DayOfMonth = request.DayOfMonth |> Option.defaultValue "1"
          ApplyDate = request.ApplyDate |> Option.defaultValue ""
          ByIntervalCount = request.ByIntervalCount |> Option.defaultValue ""
          ByIntervalUnit = request.ByIntervalUnit |> Option.defaultValue ""
          ByIntervalStartDate = request.ByIntervalStartDate |> Option.defaultValue ""
          ByIntervalEndDate = request.ByIntervalEndDate |> Option.defaultValue ""
          Type = request.Type |> Option.defaultValue "bill" }

    /// Humanize a Postgres constraint violation into a user-facing form error.
    let private friendlyDbError (ex: PostgresException) : string =
        match ex.SqlState with
        | "23514" -> "A required field is missing for the chosen schedule type (interval schedules require a start date)."
        | "23505" -> "A record with this value already exists."
        | "23503" -> "A referenced record does not exist."
        | _ -> ex.Message

    let newBillPostHandler : HttpHandler =
        RouteUtils.withSession (fun session next ctx -> task {
            let! request = ctx.BindFormAsync<EditRecurringTransactionRequest>()
            let database = ctx.GetService<IRecurringTransactionDatabase>()

            let today = DateTimeOffset.UtcNow
            match EditRecurringTransactionRequest.Validate request None today with
            | Error msg ->
                let model = modelFromFailedRequest request msg

                let view =
                    model
                    |> NewBill
                    |> Views.createOrEditBillPage
                    |> htmlView
                    >=> setStatusCode 422

                return! view next ctx
            | Ok partialTransaction ->
                try
                    let! _created = database.CreateAsync(session.UserId, partialTransaction)
                    return! redirectTo false "/recurring" next ctx
                with
                | :? PostgresException as ex when (ex.SqlState = "23514" || ex.SqlState = "23505" || ex.SqlState = "23503") ->
                    let model = modelFromFailedRequest request (friendlyDbError ex)
                    let view =
                        model
                        |> NewBill
                        |> Views.createOrEditBillPage
                        |> htmlView
                        >=> setStatusCode 400
                    return! view next ctx
        })

    let existingBillPostHandler (billId : int64) : HttpHandler =
        RouteUtils.withSession (fun session next ctx -> task {
            let! request = ctx.BindFormAsync<EditRecurringTransactionRequest>()
            let database = ctx.GetService<IRecurringTransactionDatabase>()

            let! existing = database.GetAsync(session.UserId, billId)
            let today = DateTimeOffset.UtcNow
            let existingEndDate =
                match existing with
                | Some t -> RecurringSchedule.intervalEndDate t.Schedule
                | None -> None

            match EditRecurringTransactionRequest.Validate request existingEndDate today with
            | Error msg ->
                let model = modelFromFailedRequest request msg

                let view =
                    (billId, model)
                    |> ExistingBill
                    |> Views.createOrEditBillPage
                    |> htmlView
                    >=> setStatusCode 422

                return! view next ctx
            | Ok partialTransaction ->
                try
                    let! _updated = database.UpdateAsync(session.UserId, billId, partialTransaction)
                    // Re-activation: if the RT was ended and this update clears or moves the end
                    // date to the future, advance LastAppliedDate so the next due date is the first
                    // future occurrence (missed occurrences are not backfilled).
                    match existing with
                    | Some existingT ->
                        match RecurringSchedule.reactivationAdvance existingT.Schedule partialTransaction.Schedule today with
                        | Some advanceTo -> do! database.UpdateLastAppliedDateAsync(session.UserId, billId, advanceTo)
                        | None -> ()
                    | None -> ()
                    return! redirectTo false "/recurring" next ctx
                with
                | :? PostgresException as ex when (ex.SqlState = "23514" || ex.SqlState = "23505" || ex.SqlState = "23503") ->
                    let model = modelFromFailedRequest request (friendlyDbError ex)
                    let view =
                        (billId, model)
                        |> ExistingBill
                        |> Views.createOrEditBillPage
                        |> htmlView
                        >=> setStatusCode 400
                    return! view next ctx
        })

    let deleteBillPostHandler (billId : int64) : HttpHandler =
        RouteUtils.withSession (fun session next ctx -> task {
            let database = ctx.GetService<IRecurringTransactionDatabase>()
            do! database.DeleteAsync(session.UserId, billId)
            return! redirectTo false "/recurring" next ctx
        })

    let toggleActiveBillPostHandler (billId : int64) : HttpHandler =
        RouteUtils.withSession (fun session next ctx -> task {
            let database = ctx.GetService<IRecurringTransactionDatabase>()

            // Get the current transaction to check its active status
            match! database.GetAsync(session.UserId, billId) with
            | Some t ->
                // An ended RT cannot be toggled: flipping `active` would not make it fire (the end
                // date governs expiry). The list page hides the toggle for ended RTs; this is the
                // server-side guard for direct posts.
                if RecurringSchedule.isEnded t.Schedule (DateTimeOffset.UtcNow) then
                    return! (setStatusCode 422 >=> text "This recurring transaction has ended. Edit its end date to re-activate it.") next ctx
                else
                    // Toggle the active status
                    do! database.SetActiveAsync(session.UserId, billId, not t.Active)
                    return! redirectTo false "/recurring" next ctx
            | None ->
                return! (setStatusCode 404 >=> text "Not found") next ctx
        })

    let matchingInterfaceHandler : HttpHandler =
        RouteUtils.withSession(fun session next ctx -> task {
            let matchingService = ctx.GetService<RecurringTransactionMatchingService>()
            let! suggestions = matchingService.GetMatchSuggestionsForUser(session.UserId)

            let model : BillMatchingViewModel =
                { MatchCandidates = suggestions }

            return! (Views.matchingPage model |> htmlView) next ctx
        })

    let executeMatchHandler (transactionId : int64) : HttpHandler =
        RouteUtils.withSession (fun session next ctx -> task {
            let! request = ctx.BindFormAsync<MatchTransactionRequest>()
            let matchingService = ctx.GetService<RecurringTransactionMatchingService>()

            let! result = matchingService.MatchTransactionToRecurringTransaction(
                session.UserId,
                transactionId,
                request.RecurringTransactionId)

            match result with
            | Ok _ ->
                return! redirectTo false "/recurring/match" next ctx
            | Error msg ->
                return! (setStatusCode 422 >=> text msg) next ctx
        })
