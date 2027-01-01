namespace FoxyBalance.Server.Services

open System
open System.Globalization
open System.Text.Json
open System.Threading.Tasks
open FoxyBalance.Database.Interfaces
open FoxyBalance.Database.Models
open FoxyBalance.Server.Models.ViewModels

/// JSON DTO for a temporary (forecast-only) recurring transaction, as carried in the
/// `tmp` query parameter. Shared by the web /forecast route and the API /api/v1/forecast
/// endpoint so both decode the same payload shape. Property names are PascalCase to match
/// the default System.Text.Json options used for (de)serialization.
[<CLIMutable>]
type TempRecurringTransactionDto =
    { Name : string
      Amount : decimal
      Week : int option
      Day : int option
      Date : int option
      IntervalCount : int option
      IntervalUnit : string option
      IntervalStart : string option   // yyyy-MM-dd; absent/unparseable → today
      IntervalEnd : string option     // yyyy-MM-dd; inclusive end date for interval schedules
      Type : string }   // "bill" | "income"

/// Totals for active recurring transactions only: income and bills (magnitudes) plus net.
type RecurringTotals = { Net : decimal; Income : decimal; Bills : decimal }

type ForecastService(
    transactionDb: ITransactionDatabase,
    recurringTransactionDb: IRecurringTransactionDatabase) =

    static member private jsonOptions = JsonSerializerOptions()

    /// Deserialize the `tmp` query parameter into temp recurring transactions.
    /// Unparseable JSON → empty list (existing behavior). Interval items without a
    /// parseable start date are anchored at today.
    static member deserializeTempItems (tmpJson : string) : TempRecurringTransaction list =
        if System.String.IsNullOrWhiteSpace tmpJson then []
        else
            try
                let dtos = JsonSerializer.Deserialize<TempRecurringTransactionDto list>(tmpJson, ForecastService.jsonOptions)
                dtos
                |> List.choose (fun d ->
                    let tempType =
                        match d.Type with
                        | "income" -> RecurringTransactionType.Income
                        | _ -> RecurringTransactionType.Bill
                    match d.Week, d.Day, d.Date, d.IntervalCount, d.IntervalUnit with
                    | Some w, Some day, _, _, _ ->
                        Some { Name = d.Name; Amount = d.Amount
                               Schedule = ScheduleType.ByWeekOfMonth
                                   { WeekOfMonth = WeekOfMonth.FromInt w
                                     DayOfWeek = enum<System.DayOfWeek> day }
                               Type = tempType }
                    | _, _, Some date, _, _ ->
                        Some { Name = d.Name; Amount = d.Amount
                               Schedule = ScheduleType.ByCalendarDate { Date = date; Apply = None }
                               Type = tempType }
                    | _, _, _, Some count, Some unit ->
                        let u = match unit with | "week" -> IntervalUnit.Week | "month" -> IntervalUnit.Month | _ -> IntervalUnit.Day
                        let startDate =
                            match d.IntervalStart with
                            | Some s ->
                                match DateTimeOffset.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None) with
                                | true, sd -> DateTimeOffset(sd.Year, sd.Month, sd.Day, 0, 0, 0, TimeSpan.Zero)
                                | false, _ -> DateTimeOffset.UtcNow.Date
                            | None -> DateTimeOffset.UtcNow.Date
                        // Inclusive end date; unparseable/absent → no end date.
                        let endDate =
                            match d.IntervalEnd with
                            | Some s ->
                                match DateTimeOffset.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None) with
                                | true, ed -> Some (DateTimeOffset(ed.Year, ed.Month, ed.Day, 0, 0, 0, TimeSpan.Zero))
                                | false, _ -> None
                            | None -> None
                        Some { Name = d.Name; Amount = d.Amount
                               Schedule = ScheduleType.ByInterval { Count = count; Unit = u; StartDate = startDate; EndDate = endDate }
                               Type = tempType }
                    | _ -> None)
            with
            | _ -> []

    /// Serialize temp recurring transactions back into the `tmp` query parameter shape.
    static member serializeTempItems (items : TempRecurringTransaction list) : string =
        let dtos =
            items
            |> List.map (fun t ->
                let typeStr = match t.Type with | RecurringTransactionType.Bill -> "bill" | RecurringTransactionType.Income -> "income"
                match t.Schedule with
                | ScheduleType.ByWeekOfMonth sched ->
                    { Name = t.Name; Amount = t.Amount
                      Week = Some (sched.WeekOfMonth.ToInt())
                      Day = Some (int sched.DayOfWeek)
                      Date = None
                      IntervalCount = None; IntervalUnit = None; IntervalStart = None; IntervalEnd = None
                      Type = typeStr }
                | ScheduleType.ByCalendarDate sched ->
                    { Name = t.Name; Amount = t.Amount
                      Week = None; Day = None; Date = Some sched.Date
                      IntervalCount = None; IntervalUnit = None; IntervalStart = None; IntervalEnd = None
                      Type = typeStr }
                | ScheduleType.ByInterval sched ->
                    let u = match sched.Unit with | IntervalUnit.Day -> "day" | IntervalUnit.Week -> "week" | IntervalUnit.Month -> "month"
                    { Name = t.Name; Amount = t.Amount
                      Week = None; Day = None; Date = None
                      IntervalCount = Some sched.Count; IntervalUnit = Some u
                      IntervalStart = Some (Format.date sched.StartDate)
                      IntervalEnd = sched.EndDate |> Option.map Format.date
                      Type = typeStr })
        JsonSerializer.Serialize<TempRecurringTransactionDto list>(dtos, ForecastService.jsonOptions)

    /// Fold income/bills totals from forecast rows (excludes status rows and toggled-off
    /// rows). Shared by the web view and the API converter so both compute identical numbers.
    static member summarize (rows : ForecastRow list) : decimal * decimal =
        rows
        |> List.filter (fun r -> r.Amount.IsSome && not r.IsToggledOff)
        |> List.choose (fun r -> r.Amount)
        |> List.fold (fun (income, bills) amt ->
            if amt >= 0M then (income + amt, bills)
            else (income, bills + abs amt)
        ) (0M, 0M)

    /// Validate the date range query parameters. Pure function — no DB access.
    /// Returns Ok(StartDate, EndDate) or Error(errorMessage).
    static member validate (startDateStr : string) (endDateStr : string) (today : DateTimeOffset) : Result<{| StartDate : DateTimeOffset; EndDate : DateTimeOffset |}, string> =
        let tryParseDate (s : string) =
            match DateTimeOffset.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None) with
            | true, d -> Some d
            | false, _ -> None

        match tryParseDate startDateStr, tryParseDate endDateStr with
        | None, _ | _, None ->
            Error "Please enter a valid start and end date (yyyy-MM-dd)."
        | Some startDate, Some endDate ->
            // startDate must be at least 1 day before endDate
            if startDate.Date >= endDate.Date then
                Error "Start date must be at least 1 day before the end date."
            // endDate must be >= today + 1 day
            elif endDate.Date < today.Date.AddDays(1.0) then
                Error "End date must be at least 1 day in the future."
            // span cannot exceed 365 days (366 distinct days = 1 year + 1 day)
            elif (endDate.Date - startDate.Date).Days > 365 then
                Error "Forecast cannot be longer than 1 year and 1 day."
            else
                Ok {| StartDate = startDate; EndDate = endDate |}

    /// Pure function — no DB access. Determines whether the forecast date range changed
    /// since the previous render, which means the carried txn allow-list is stale (its ids
    /// refer to events from the old range) and should be dropped so new events default to on.
    /// Returns true when toggles are active (`hasToggled`) and the prev dates are missing or
    /// differ from the current dates.
    static member datesChangedSince (hasToggled : bool) (prevStartDate : string option) (prevEndDate : string option) (startDateStr : string) (endDateStr : string) : bool =
        if not hasToggled then false
        else
            match prevStartDate, prevEndDate with
            | Some prevStart, Some prevEnd -> not (prevStart = startDateStr && prevEnd = endDateStr)
            | _ -> true

    /// Sign an amount based on transaction type: Credit → +, everything else → −.
    static member private signedAmount (amount : decimal) (txType : TransactionType) : decimal =
        match txType with
        | Credit -> amount
        | _ -> -amount

    /// Label for the transaction type, used in the table's "Type" column.
    static member private typeLabel (txType : TransactionType) : string =
        match txType with
        | Credit -> "Income"
        | TransactionType.Bill _ -> "Bill"
        | Check _ -> "Check"
        | Debit -> "Debit"

    /// Build the full forecast: backfill real transactions then project recurring ones.
    /// The `now` parameter defaults to UtcNow so tests can anchor it deterministically.
    /// `includedEventIds` when Some determines which events are toggled on (off = excluded from calc).
    /// `excludedEventIds` when Some is a deny-list of event ids toggled off; the allow-list
    /// wins when both are supplied.
    /// `overrideStartingBalance` when Some replaces the DB-computed starting balance.
    /// `temporaryRecurringTransactions` are forecast-only recurring bills never persisted to DB.
    /// Tally income/bills/net for active recurring transactions with occurrences in
    /// [startDate, endDate] (inclusive). Real transactions are never summed — only their
    /// (recurringTransactionId, date) pairs, via ListBookedRecurringDatesAsync, are used to
    /// suppress occurrences already booked (same rules as BuildForecastAsync: month schedules
    /// by calendar month, intervals by exact date or on/before LastAppliedDate).
    member this.TotalsForRangeAsync(userId : UserId, startDate : DateTimeOffset, endDate : DateTimeOffset) : Task<RecurringTotals> =
        task {
            let! recs = recurringTransactionDb.ListAsync(userId, true)
            let! booked = transactionDb.ListBookedRecurringDatesAsync(userId, startDate, endDate)
            let bookedDates = booked |> Seq.map (fun (id, d) -> (id, d.Date)) |> Set.ofSeq
            let bookedMonths = booked |> Seq.map (fun (id, d) -> (id, d.Year, d.Month)) |> Set.ofSeq
            let isSuppressed (rt : RecurringTransaction) (d : DateTimeOffset) =
                match rt.Schedule with
                | ScheduleType.ByInterval _ ->
                    bookedDates.Contains (rt.Id, d.Date)
                    || (rt.LastAppliedDate |> Option.exists (fun la -> d.Date <= la.Date))
                | _ ->
                    bookedMonths.Contains (rt.Id, d.Year, d.Month)
            let (income, bills) =
                recs
                |> Seq.collect (fun rt ->
                    RecurringSchedule.enumerateOccurrences rt.Schedule startDate endDate
                    |> List.filter (fun d -> not (isSuppressed rt d))
                    |> List.map (fun _ -> rt))
                |> Seq.fold (fun (inc, bil) rt ->
                    match rt.Type with
                    | RecurringTransactionType.Income -> (inc + rt.Amount, bil)
                    | RecurringTransactionType.Bill -> (inc, bil + rt.Amount)
                ) (0M, 0M)
            return { Net = income - bills; Income = income; Bills = bills }
        }

    /// Current UTC calendar month totals: delegates to TotalsForRangeAsync for the 1st through
    /// the last day of `now`'s month (defaults to UtcNow).
    member this.CurrentMonthTotalsAsync(userId : UserId, ?now : DateTimeOffset) : Task<RecurringTotals> =
        let now = defaultArg now DateTimeOffset.UtcNow
        let startDate = DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero)
        let endDate = DateTimeOffset(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month), 0, 0, 0, TimeSpan.Zero)
        this.TotalsForRangeAsync(userId, startDate, endDate)

    member this.BuildForecastAsync(userId : UserId, startDate : DateTimeOffset, endDate : DateTimeOffset,
                                   ?now : DateTimeOffset,
                                   ?includedEventIds : Set<string>,
                                   ?excludedEventIds : Set<string>,
                                   ?overrideStartingBalance : decimal,
                                   ?temporaryRecurringTransactions : TempRecurringTransaction list)
                                   : Task<ForecastViewModel> =
        let now = defaultArg now DateTimeOffset.UtcNow
        let todayDate = now.Date
        let tempItems = defaultArg temporaryRecurringTransactions []
        task {
            // 1. Starting balance: all transactions before startDate, including pending.
            let! startingSum = transactionDb.SumAsOfDateAsync(userId, startDate, true)
            let dbBalance = startingSum.Sum
            // Apply user override if provided; otherwise use the DB-computed balance.
            let startingBalance = defaultArg overrideStartingBalance dbBalance

            // 2. Real transactions in [startDate, endDate].
            let! realTxns = transactionDb.ListInRangeAsync(userId, startDate, endDate)
            let realEvents =
                realTxns
                |> Seq.toList
                |> List.map (fun t ->
                    {| Date = t.DateCreated
                       Label = ForecastService.typeLabel t.Type
                       Description = t.Name
                       Amount = Some (ForecastService.signedAmount t.Amount t.Type)
                       EventId = sprintf "t%i" t.Id
                       IsTemporary = false |})

            // 3. Predicted recurring transactions: active ones, occurrences in [startDate, endDate].
            // A predicted occurrence is suppressed when a real transaction (including the
            // auto-generated pending one created by RecurringTransactionApplicationService)
            // already exists for this recurring transaction in the same calendar month — this
            // avoids double-counting once the hourly application job has booked the occurrence.
            // The date range is the source of truth; there is no blanket "future-only" filter.
            let! recs = recurringTransactionDb.ListAsync(userId, true)
            let recsList = Seq.toList recs
            // (recurringTransactionId, year, month) for every real transaction linked to a
            // recurring transaction within the forecast range. Used for month-based schedules.
            let appliedRecurrenceMonths =
                realTxns
                |> Seq.toList
                |> List.choose (fun t ->
                    t.RecurringTransactionId
                    |> Option.map (fun rid -> rid, t.DateCreated.Year, t.DateCreated.Month))
                |> Set.ofList
            // (recurringTransactionId, date) for every real transaction linked to a recurring
            // transaction within the forecast range. Interval schedules can have several
            // occurrences per month, so they suppress per exact occurrence date instead.
            let appliedRecurrenceDates =
                realTxns
                |> Seq.toList
                |> List.choose (fun t ->
                    t.RecurringTransactionId
                    |> Option.map (fun rid -> rid, t.DateCreated.Date))
                |> Set.ofList
            // An interval occurrence is also suppressed when it's on or before the recurring
            // transaction's last applied date: the application job applies occurrences in
            // order, so everything <= lastAppliedDate was already booked (possibly before
            // the forecast range start).
            let isSuppressed (rt: RecurringTransaction) (d: DateTimeOffset) =
                match rt.Schedule with
                | ScheduleType.ByInterval _ ->
                    appliedRecurrenceDates.Contains (rt.Id, d.Date)
                    || (rt.LastAppliedDate |> Option.exists (fun la -> d.Date <= la.Date))
                | _ ->
                    appliedRecurrenceMonths.Contains (rt.Id, d.Year, d.Month)
            let predictedEvents =
                recsList
                |> List.collect (fun rt ->
                    RecurringSchedule.enumerateOccurrences rt.Schedule startDate endDate
                    |> List.filter (fun d -> not (isSuppressed rt d))
                    |> List.map (fun d ->
                        {| Date = d
                           Label = match rt.Type with | RecurringTransactionType.Bill -> "Bill" | RecurringTransactionType.Income -> "Income"
                           Description = rt.Name
                           Amount = Some (match rt.Type with | RecurringTransactionType.Bill -> -rt.Amount | RecurringTransactionType.Income -> rt.Amount)
                           EventId = sprintf "r%i-%s" rt.Id (Format.date d)
                           IsTemporary = false |}))

            // 3b. Temporary recurring transactions (forecast-only, never persisted).
            let tempEvents =
                tempItems
                |> List.indexed
                |> List.collect (fun (i, t) ->
                    RecurringSchedule.enumerateOccurrences t.Schedule startDate endDate
                    |> List.filter (fun d -> d.Date > todayDate)
                    |> List.map (fun d ->
                        {| Date = d
                           Label = match t.Type with | RecurringTransactionType.Bill -> "Bill" | RecurringTransactionType.Income -> "Income"
                           Description = t.Name
                           Amount = Some (match t.Type with | RecurringTransactionType.Bill -> -t.Amount | RecurringTransactionType.Income -> t.Amount)
                           EventId = sprintf "x%i-%s" i (Format.date d)
                           IsTemporary = true |}))

            // 4. Sort ascending by date (stable; real before predicted on ties).
            let allEvents =
                realEvents @ predictedEvents @ tempEvents
                |> List.sortBy (fun e -> e.Date.DateTime)

            // 5. Build rows and chart arrays by folding from starting balance.
            // Toggled-off events: balance unchanged (row shows carried balance), chart entry skipped.
            // The allow-list (includedEventIds) wins when both toggle sets are supplied.
            let isToggledOff (eventId : string) (isTemporary : bool) =
                if isTemporary then false
                else
                    match includedEventIds, excludedEventIds with
                    | Some ids, _ -> not (ids.Contains eventId)
                    | None, Some excluded -> excluded.Contains eventId
                    | None, None -> false

            let rowsWithBalances =
                allEvents
                |> List.fold (fun (rows, balance, chartDates, chartBalances) e ->
                    let toggledOff = isToggledOff e.EventId e.IsTemporary
                    let newBalance =
                        if toggledOff then balance
                        else balance + e.Amount.Value
                    let row =
                        { Date = e.Date
                          Label = e.Label
                          Description = e.Description
                          Amount = e.Amount
                          RunningBalance = newBalance
                          EventId = Some e.EventId
                          IsToggledOff = toggledOff
                          IsTemporary = e.IsTemporary }
                    let chartDate = Format.date e.Date
                    let nextRows = rows @ [row]
                    if toggledOff then
                        (nextRows, newBalance, chartDates, chartBalances)
                    else
                        let nextChartDates = chartDates @ [chartDate]
                        let nextChartBalances = chartBalances @ [newBalance]
                        (nextRows, newBalance, nextChartDates, nextChartBalances)
                ) ([], startingBalance, [Format.date startDate], [startingBalance])

            let (eventRows, finalBalance, chartDates, chartBalances) = rowsWithBalances

            // 6. Leading "Starting balance" row and trailing "Projected end-date balance" row.
            let startingRow =
                { Date = startDate
                  Label = "Starting balance"
                  Description = ""
                  Amount = None
                  RunningBalance = startingBalance
                  EventId = None
                  IsToggledOff = false
                  IsTemporary = false }

            let projectedRow =
                { Date = endDate
                  Label = "Projected end-date balance"
                  Description = ""
                  Amount = None
                  RunningBalance = finalBalance
                  EventId = None
                  IsToggledOff = false
                  IsTemporary = false }

            let allRows = [startingRow] @ eventRows @ [projectedRow]

            let model : ForecastViewModel =
                { Error = None
                  StartDateStr = Format.date startDate
                  EndDateStr = Format.date endDate
                  StartDate = startDate
                  EndDate = endDate
                  StartingBalance = startingBalance
                  OverrideStartingBalanceStr = ""
                  Rows = allRows
                  ChartDates = chartDates
                  ChartBalances = chartBalances
                  TmpJson = ""
                  TempItems = []
                  TempItemForm = TempRecurringTransactionForm.Empty }

            return model
        }

    /// Validate a temporary recurring transaction form. Pure function — no DB access.
    /// `typeStr` is "bill" or "income".
    static member validateTempItem
        (name : string) (amount : string) (scheduleType : string)
        (week : string) (day : string) (date : string)
        (typeStr : string)
        : Result<TempRecurringTransaction, string> =
        ForecastService.validateTempItemCore (name, amount, scheduleType, week, day, date, typeStr, None, None, None, None, None)

    /// Variant of validateTempItem with interval parameters (only consulted when
    /// `scheduleType` is "interval"). `intervalStart` is optional and defaults to `today`
    /// (also when unparseable). `intervalEnd` is an optional inclusive end date; when provided it
    /// must parse and be strictly after the start date. `today` defaults to UtcNow so tests can
    /// anchor it.
    /// (F# cannot overload curried methods, so this is a separate member name.)
    static member validateTempItemWithInterval
        (name : string) (amount : string) (scheduleType : string)
        (week : string) (day : string) (date : string)
        (typeStr : string)
        (intervalCount : string option, intervalUnit : string option, intervalStart : string option, intervalEnd : string option, today : DateTimeOffset option)
        : Result<TempRecurringTransaction, string> =
        ForecastService.validateTempItemCore (name, amount, scheduleType, week, day, date, typeStr, intervalCount, intervalUnit, intervalStart, intervalEnd, today)

    static member private validateTempItemCore
        (name : string, amount : string, scheduleType : string,
         week : string, day : string, date : string,
         typeStr : string,
         intervalCount : string option, intervalUnit : string option, intervalStart : string option, intervalEnd : string option, today : DateTimeOffset option)
        : Result<TempRecurringTransaction, string> =
        let trimmedName = name.Trim()
        if System.String.IsNullOrEmpty trimmedName then
            Error "You must enter a name for this temporary recurring transaction."
        else
            let typeResult =
                match typeStr with
                | "income" -> Ok RecurringTransactionType.Income
                | "bill" -> Ok RecurringTransactionType.Bill
                | other -> Error $"Unrecognized transaction type {other}."

            match typeResult with
            | Error e -> Error e
            | Ok tempType ->
                match System.Decimal.TryParse (amount : string) with
                | false, _ -> Error $"Could not parse {amount} to a number or decimal."
                | true, amt when amt < 0.01M -> Error "Amount must be greater than 0.01."
                | true, amt when amt % 0.01M <> 0M -> Error "Amount cannot have more than two decimal places."
                | true, amt ->
                    match scheduleType with
                    | "week" ->
                        let weekOk, weekVal = System.Int32.TryParse week
                        let dayOk, dayVal = System.Int32.TryParse day
                        if not weekOk || weekVal < 1 || weekVal > 4 then
                            Error "Week of month must be between 1 and 4."
                        elif not dayOk || dayVal < 0 || dayVal > 6 then
                            Error "Day of week must be between 0 (Sunday) and 6 (Saturday)."
                        else
                            Ok { Name = trimmedName; Amount = amt
                                 Schedule = ByWeekOfMonth { WeekOfMonth = WeekOfMonth.FromInt weekVal; DayOfWeek = enum<System.DayOfWeek> dayVal }
                                 Type = tempType }
                    | "date" ->
                        let dateOk, dateVal = System.Int32.TryParse date
                        if not dateOk || dateVal < 1 || dateVal > 31 then
                            Error "Date of month must be between 1 and 31."
                        else
                            Ok { Name = trimmedName; Amount = amt
                                 Schedule = ByCalendarDate { Date = dateVal; Apply = None }
                                 Type = tempType }
                    | "interval" ->
                        let todayDate = (defaultArg today DateTimeOffset.UtcNow).Date
                        let countOk, countVal = System.Int32.TryParse (defaultArg intervalCount "")
                        if not countOk || countVal < 1 then
                            Error "Interval count must be a positive integer."
                        else
                            let unit =
                                match defaultArg intervalUnit "" with
                                | "day" -> Some IntervalUnit.Day
                                | "week" -> Some IntervalUnit.Week
                                | "month" -> Some IntervalUnit.Month
                                | other -> None
                            match unit with
                            | None ->
                                let unitStr = defaultArg intervalUnit ""
                                Error $"Unrecognized interval unit {unitStr}. Use day, week, or month."
                            | Some u ->
                                let startDate =
                                    match intervalStart with
                                    | Some s when not (System.String.IsNullOrWhiteSpace s) ->
                                        match DateTimeOffset.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None) with
                                        | true, sd -> DateTimeOffset(sd.Year, sd.Month, sd.Day, 0, 0, 0, TimeSpan.Zero)
                                        | false, _ -> todayDate
                                    | _ -> todayDate
                                // Optional inclusive end date: when provided it must parse and be
                                // strictly after the start date.
                                match intervalEnd with
                                | Some s when not (System.String.IsNullOrWhiteSpace s) ->
                                    match DateTimeOffset.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None) with
                                    | false, _ -> Error "Interval end date must be a valid date (yyyy-MM-dd)."
                                    | true, ed ->
                                        let endDate = DateTimeOffset(ed.Year, ed.Month, ed.Day, 0, 0, 0, TimeSpan.Zero)
                                        if endDate.Date <= startDate.Date then
                                            Error "Interval end date must be after the start date."
                                        else
                                            Ok { Name = trimmedName; Amount = amt
                                                 Schedule = ByInterval { Count = countVal; Unit = u; StartDate = startDate; EndDate = Some endDate }
                                                 Type = tempType }
                                | _ ->
                                    Ok { Name = trimmedName; Amount = amt
                                         Schedule = ByInterval { Count = countVal; Unit = u; StartDate = startDate; EndDate = None }
                                         Type = tempType }
                    | other ->
                        Error $"Unrecognized schedule type {other}."
