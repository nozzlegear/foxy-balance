namespace FoxyBalance.Server.Services

open System
open FoxyBalance.Database.Models

module RecurringSchedule =

    /// Calculate the target date for a given schedule within the month of `referenceDate`.
    /// For `ByCalendarDate`:
    ///   - if `Date` exists in the month, use it directly;
    ///   - if `Date` exceeds the month's day count and `Apply` is set, fall back to the last
    ///     day of the month (LastDayOfMonth) or the 1st of the next month (NextMonth1st);
    ///   - otherwise (Apply = None), skip the month (return None) — legacy behavior.
    /// For `ByWeekOfMonth`, returns the Nth occurrence of the specified day of week in that month.
    let targetDateForMonth (schedule : ScheduleType) (referenceDate : DateTimeOffset) : DateTimeOffset option =
        match schedule with
        | ScheduleType.ByCalendarDate sched ->
            let daysInMonth = DateTime.DaysInMonth(referenceDate.Year, referenceDate.Month)
            if sched.Date <= daysInMonth then
                DateTimeOffset(referenceDate.Year, referenceDate.Month, sched.Date, 0, 0, 0, referenceDate.Offset)
                |> Some
            else
                match sched.Apply with
                | Some LastDayOfMonth ->
                    DateTimeOffset(referenceDate.Year, referenceDate.Month, daysInMonth, 0, 0, 0, referenceDate.Offset)
                    |> Some
                | Some NextMonth1st ->
                    let next = referenceDate.AddMonths(1)
                    DateTimeOffset(next.Year, next.Month, 1, 0, 0, 0, referenceDate.Offset)
                    |> Some
                | None ->
                    None
        | ScheduleType.ByWeekOfMonth sched ->
            let firstDayOfMonth = DateTimeOffset(referenceDate.Year, referenceDate.Month, 1, 0, 0, 0, referenceDate.Offset)
            let daysUntilTargetDay = (int sched.DayOfWeek - int firstDayOfMonth.DayOfWeek + 7) % 7
            let firstTargetDayOfMonth = firstDayOfMonth.AddDays(float daysUntilTargetDay)
            let weeksToAdd = sched.WeekOfMonth.ToInt() - 1
            firstTargetDayOfMonth.AddDays(float (weeksToAdd * 7))
            |> Some
        | ScheduleType.ByInterval _ ->
            // ByInterval doesn't work on a per-month basis.
            // targetDateForMonth is not meaningful for ByInterval.
            None

    /// Step function for a ByInterval schedule: the k-th occurrence anchored at `startDate`.
    /// Steps by index so month arithmetic doesn't drift
    /// (chaining AddMonths would clamp, e.g. Jan 31 + 3mo = Apr 30, + 3mo = Jul 30).
    let private intervalStep (count: int) (unit: IntervalUnit) (startDate: DateTimeOffset) (i: int) : DateTimeOffset =
        match unit with
        | Day -> startDate.AddDays(float (count * i))
        | Week -> startDate.AddDays(float (count * 7 * i))
        | Month -> startDate.AddMonths(count * i)

    /// For a ByInterval schedule anchored at `startDate`, compute the next due date given the
    /// last applied date. Returns (isDue, dueDate): isDue is true when currentDate is on or
    /// after the due date; dueDate is the occurrence date when due, otherwise currentDate.
    /// Never applied: due iff currentDate >= startDate (the first occurrence gates application).
    /// Otherwise: due iff the smallest occurrence strictly after lastApplied has arrived.
    let dueDateByInterval (count: int) (unit: IntervalUnit) (startDate: DateTimeOffset) (lastApplied: DateTimeOffset option) (currentDate: DateTimeOffset) : bool * DateTimeOffset =
        let step = intervalStep count unit startDate
        let nextDue =
            match lastApplied with
            | None -> step 0
            | Some last ->
                // Estimate a starting index near lastApplied, then correct in both directions
                // (month clamping makes the estimate inexact, e.g. Jan 31 anchor).
                let est =
                    match unit with
                    | Day -> max 0 ((last.Date - startDate.Date).Days / count)
                    | Week -> max 0 ((last.Date - startDate.Date).Days / (count * 7))
                    | Month -> max 0 (((last.Year - startDate.Year) * 12 + (last.Month - startDate.Month)) / count)
                let rec walkUp k = if (step k).Date > last.Date then k else walkUp (k + 1)
                let rec walkDown k = if k > 0 && (step (k - 1)).Date > last.Date then walkDown (k - 1) else k
                step (walkDown (walkUp est))
        let due = currentDate.Date >= nextDue.Date
        let stampDate = if due then nextDue else currentDate
        (due, stampDate)

    /// Enumerate occurrences for ByInterval schedule type.
    /// Steps by the interval from the schedule's start date and collects all occurrences
    /// within [from, to].
    /// When `endDate` is set it is an inclusive upper bound: occurrences after it are dropped.
    let private enumerateOccurrencesByInterval (count: int) (unit: IntervalUnit) (startDate: DateTimeOffset) (endDate: DateTimeOffset option) (from : DateTimeOffset) (to' : DateTimeOffset) : DateTimeOffset list =
        let fromDate = from.Date
        let toDate = to'.Date
        let endDateDate = endDate |> Option.map (fun e -> e.Date)
        let step = intervalStep count unit startDate
        let rec loop (i: int) acc =
            let current = step i
            let currentDate = current.Date
            let pastEnd = match endDateDate with Some ed -> currentDate > ed | None -> false
            if currentDate > toDate || pastEnd then acc
            else
                let nextAcc = if currentDate >= fromDate then current :: acc else acc
                loop (i + 1) nextAcc
        loop 0 []
        |> List.sort

    /// Enumerate all occurrences of `schedule` that fall within `[from, to]` (inclusive on both ends),
    /// ascending. For each calendar month overlapping the range, yields `targetDateForMonth` when it
    /// falls within the range.
    let enumerateOccurrences (schedule : ScheduleType) (from : DateTimeOffset) (to' : DateTimeOffset) : DateTimeOffset list =
        match schedule with
        | ScheduleType.ByInterval { Count = count; Unit = unit; StartDate = startDate; EndDate = endDate } ->
            enumerateOccurrencesByInterval count unit startDate endDate from to'
        | _ ->
            // For ByWeekOfMonth and ByCalendarDate, use the month-looping approach
            let fromDate = from.Date
            let toDate = to'.Date
            let offset = from.Offset

            let rec monthLoop (year, month) acc =
                let candidateOpt = targetDateForMonth schedule (DateTimeOffset(year, month, 1, 0, 0, 0, offset))
                let nextAcc =
                    match candidateOpt with
                    | Some candidate ->
                        let candidateDate = candidate.Date
                        if candidateDate >= fromDate && candidateDate <= toDate then
                            candidate :: acc
                        else
                            acc
                    | None ->
                        acc
                let nextYear, nextMonth =
                    if month = 12 then (year + 1, 1) else (year, month + 1)
                let nextMonthStart = DateTime(nextYear, nextMonth, 1)
                if nextMonthStart > toDate then nextAcc
                else monthLoop (nextYear, nextMonth) nextAcc

            let startYear, startMonth = fromDate.Year, fromDate.Month
            monthLoop (startYear, startMonth) []
            |> List.sort

    /// The latest occurrence of a ByInterval schedule on or before `date`, or None when there is
    /// none (e.g. the start date is after `date`). Occurrences after the schedule's inclusive end
    /// date do not exist, so the target is capped at the end date. Used to advance
    /// LastAppliedDate when re-activating an ended interval RT so the next due date is the first
    /// future occurrence (missed occurrences are not backfilled).
    let latestOccurrenceOnOrBefore (schedule: ScheduleType) (date: DateTimeOffset) : DateTimeOffset option =
        match schedule with
        | ScheduleType.ByInterval { Count = count; Unit = unit; StartDate = startDate; EndDate = endDate } ->
            let targetDate = date.Date
            let effectiveTarget =
                match endDate with
                | Some e -> min targetDate e.Date
                | None -> targetDate
            let step = intervalStep count unit startDate
            // Estimate an index near effectiveTarget, then correct in both directions (month
            // clamping makes the estimate inexact). Find the smallest k with step(k) > effectiveTarget;
            // the latest occurrence on or before effectiveTarget is step(k - 1).
            let est =
                match unit with
                | Day -> max 0 ((effectiveTarget - startDate.Date).Days / count)
                | Week -> max 0 ((effectiveTarget - startDate.Date).Days / (count * 7))
                | Month -> max 0 (((effectiveTarget.Year - startDate.Year) * 12 + (effectiveTarget.Month - startDate.Month)) / count)
            let rec walkUp k = if (step k).Date > effectiveTarget then k else walkUp (k + 1)
            let rec walkDown k = if k > 0 && (step (k - 1)).Date > effectiveTarget then walkDown (k - 1) else k
            let latestIdx = walkDown (walkUp est) - 1
            if latestIdx < 0 then None else Some (step latestIdx)
        | _ ->
            // Only interval schedules carry an end date / need re-activation advance.
            None

    /// True when an interval schedule's inclusive end date has passed (the RT is "ended").
    /// Non-interval schedules never end. The row's Active flag is independent of this.
    let isEnded (schedule: ScheduleType) (today: DateTimeOffset) : bool =
        match schedule with
        | ScheduleType.ByInterval iv ->
            match iv.EndDate with
            | Some e -> e.Date < today.Date
            | None -> false
        | _ -> false

    /// The interval schedule's end date, or None for non-interval schedules or schedules
    /// without an end date.
    let intervalEndDate (schedule: ScheduleType) : DateTimeOffset option =
        match schedule with
        | ScheduleType.ByInterval iv -> iv.EndDate
        | _ -> None

    /// When an update re-activates an ended interval RT (old end date has passed, new end date is
    /// absent or still in the future), returns the LastAppliedDate advance target: the latest
    /// occurrence of the NEW schedule on or before `today`. None when no advance is needed.
    let reactivationAdvance (oldSchedule: ScheduleType) (newSchedule: ScheduleType) (today: DateTimeOffset) : DateTimeOffset option =
        match oldSchedule, newSchedule with
        | ScheduleType.ByInterval oldIv, ScheduleType.ByInterval newIv ->
            if isEnded oldSchedule today && not (isEnded newSchedule today) then
                latestOccurrenceOnOrBefore newSchedule today
            else
                None
        | _ -> None
