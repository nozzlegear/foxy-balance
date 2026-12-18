namespace FoxyBalance.CLI.Commands

open System
open FSharp.SystemCommandLine
open FSharp.SystemCommandLine.Input
open FoxyBalance.CLI
open FoxyBalance.CLI.Domain
open FoxyBalance.CLI.TokenStore
open FoxyBalance.CLI.Formatters

module Forecast =

    /// A parsed `--temp` key=value spec.
    type TempSpec =
        { Name: string
          Amount: decimal
          Type: string                 // "bill" | "income"
          Week: int option
          Day: int option
          Date: int option
          IntervalCount: int option
          IntervalUnit: string option  // "day" | "week" | "month"
          IntervalStart: string option // yyyy-MM-dd, interval schedules only
          IntervalEnd: string option }  // yyyy-MM-dd, optional inclusive end (interval only)

    /// Parse a `--temp` spec: comma-separated key=value pairs. Keys: name (required),
    /// amount (required), type (bill|income, default bill), and exactly one schedule:
    /// week=N,day=M (1-4, 0-6) / date=D (1-31) / every=N,unit=day|week|month, plus optional
    /// start=yyyy-MM-dd and end=yyyy-MM-dd (inclusive) for intervals (ignored otherwise).
    /// Names containing ',' or '=' are unsupported.
    let parseTempSpec (spec: string) : Result<TempSpec, string> =
        let kv =
            spec.Split(',')
            |> Array.map (fun p -> p.Trim())
            |> Array.filter (fun p -> p <> "")
            |> Array.map (fun p ->
                match p.Split('=', 2) with
                | [| k; v |] -> (k.Trim().ToLowerInvariant(), v.Trim())
                | [| k |] -> (k.Trim().ToLowerInvariant(), "")
                | _ -> ("", ""))
            |> Array.fold (fun (m: Map<string, string>) (k, v) -> m.Add(k, v)) Map.empty

        let tryGet key = Map.tryFind key kv

        let require key =
            match tryGet key with
            | Some v when not (String.IsNullOrWhiteSpace v) -> Ok v
            | _ -> Error $"Temp item is missing required key '{key}'."

        let parseInt key =
            match tryGet key with
            | None -> Ok None
            | Some v ->
                match Int32.TryParse v with
                | true, n -> Ok (Some n)
                | false, _ -> Error $"Temp item key '{key}' must be an integer (got '{v}')."

        let parseAmount () =
            match require "amount" with
            | Error e -> Error e
            | Ok v ->
                match Decimal.TryParse v with
                | true, d -> Ok d
                | false, _ -> Error $"Temp item key 'amount' must be a number (got '{v}')."

        let parseType () =
            match tryGet "type" with
            | None -> Ok "bill"
            | Some t when t = "bill" || t = "income" -> Ok t
            | Some t -> Error $"Temp item key 'type' must be 'bill' or 'income' (got '{t}')."

        let parseSchedule () =
            let hasWeek = kv.ContainsKey "week"
            let hasDay = kv.ContainsKey "day"
            let hasDate = kv.ContainsKey "date"
            let hasEvery = kv.ContainsKey "every"
            let hasUnit = kv.ContainsKey "unit"
            let scheduleKinds =
                [ if hasWeek && hasDay then yield "week"
                  if hasDate then yield "date"
                  if hasEvery && hasUnit then yield "interval" ]
            match scheduleKinds with
            | [] ->
                Error "Temp item must specify exactly one schedule: week=N,day=M / date=D / every=N,unit=day|week|month."
            | [ "week" ] ->
                match parseInt "week", parseInt "day" with
                | Ok (Some w), Ok (Some d) when w >= 1 && w <= 4 && d >= 0 && d <= 6 ->
                    Ok (Some w, Some d, None, None, None, None, None)
                | Ok (Some w), _ when w < 1 || w > 4 ->
                    Error "Temp item key 'week' must be between 1 and 4."
                | _, Ok (Some d) when d < 0 || d > 6 ->
                    Error "Temp item key 'day' must be between 0 (Sunday) and 6 (Saturday)."
                | Error e, _ | _, Error e -> Error e
                | _ -> Error "Temp item keys 'week' and 'day' must both be integers."
            | [ "date" ] ->
                match parseInt "date" with
                | Ok (Some d) when d >= 1 && d <= 31 -> Ok (None, None, Some d, None, None, None, None)
                | Ok (Some _) -> Error "Temp item key 'date' must be between 1 and 31."
                | Ok None -> Error "Temp item key 'date' must be an integer."
                | Error e -> Error e
            | [ "interval" ] ->
                match parseInt "every" with
                | Error e -> Error e
                | Ok countOpt ->
                    match countOpt with
                    | Some n when n < 1 -> Error "Temp item key 'every' must be a positive integer."
                    | Some n ->
                        match tryGet "unit" with
                        | Some u when u = "day" || u = "week" || u = "month" ->
                            Ok (None, None, None, Some n, Some u, tryGet "start", tryGet "end")
                        | Some u -> Error $"Temp item key 'unit' must be 'day', 'week', or 'month' (got '{u}')."
                        | None -> Error "Temp item is missing required key 'unit'."
                    | None -> Error "Temp item key 'every' must be an integer."
            | _ ->
                Error "Temp item must specify exactly one schedule: week=N,day=M / date=D / every=N,unit=day|week|month."

        match require "name", parseAmount (), parseType (), parseSchedule () with
        | Error e, _, _, _ -> Error e
        | _, Error e, _, _ -> Error e
        | _, _, Error e, _ -> Error e
        | _, _, _, Error e -> Error e
        | Ok name, Ok amount, Ok typ, Ok (week, day, date, intervalCount, intervalUnit, intervalStart, intervalEnd) ->
            Ok { Name = name; Amount = amount; Type = typ
                 Week = week; Day = day; Date = date
                 IntervalCount = intervalCount; IntervalUnit = intervalUnit; IntervalStart = intervalStart
                 IntervalEnd = intervalEnd }

    /// Convert a parsed spec into the `tmp` JSON DTO shape.
    let tempSpecToItemDto (s: TempSpec) : TempRecurringTransactionItemDto =
        { Name = s.Name
          Amount = s.Amount
          Week = s.Week
          Day = s.Day
          Date = s.Date
          IntervalCount = s.IntervalCount
          IntervalUnit = s.IntervalUnit
          IntervalStart = s.IntervalStart
          IntervalEnd = s.IntervalEnd
          Type = s.Type }

    /// Parse all `--temp` specs and serialize them to the `tmp` query parameter JSON.
    /// Returns None when no specs were given.
    let buildTempJson (specs: string list) : Result<string option, string> =
        if List.isEmpty specs then Ok None
        else
            (Ok [], specs)
            ||> List.fold (fun acc spec ->
                match acc, parseTempSpec spec with
                | Ok items, Ok s -> Ok (items @ [tempSpecToItemDto s])
                | Error e, _ -> Error e
                | _, Error e -> Error e)
            |> Result.map (fun items ->
                Some (Codecs.tempRecurringTransactionItemsJson items))

    /// `forecast view`: GET /api/v1/forecast?startDate=&endDate=&exclude=&overrideBalance=&tmp=
    let viewCommand : System.CommandLine.Command =
        let startOpt = optionMaybe<string> "--start" |> desc "Forecast start date yyyy-MM-dd (default: today)"
        let endOpt = optionMaybe<string> "--end" |> desc "Forecast end date yyyy-MM-dd (default: today + 30 days)"
        let overrideBalanceOpt = optionMaybe<string> "--override-balance" |> desc "Override the starting balance with this amount"
        let excludeOpt = option<string[]> "--exclude" |> desc "Exclude an event by its Event ID from the forecast (repeatable, e.g. --exclude r45-2027-01-15)"
        let tempOpt = option<string[]> "--temp" |> desc "Add a temporary recurring transaction (repeatable): name=...,amount=...,type=bill|income,week=N,day=M | date=D | every=N,unit=day|week|month[,start=yyyy-MM-dd][,end=yyyy-MM-dd]"
        let jsonOpt = option<bool> "--json" |> desc "Output as JSON (includes HATEOAS links)" |> defaultValue false

        let action (ctx: ActionContext) =
            let start = ctx.ParseResult.GetValue<string option> "--start"
            let endDate = ctx.ParseResult.GetValue<string option> "--end"
            let overrideBalance = ctx.ParseResult.GetValue<string option> "--override-balance"
            let excludes = ctx.ParseResult.GetValue<string[]> "--exclude"
            let temps = ctx.ParseResult.GetValue<string[]> "--temp"
            let jsonFlag = ctx.ParseResult.GetValue<bool> "--json"
            async {
                match buildTempJson (Array.toList temps) with
                | Error e ->
                    printfn "Error: %s" e
                    return ExitCodes.generalError
                | Ok tmpJsonOpt ->
                    let queryParts =
                        [ match start with
                          | Some s when not (String.IsNullOrWhiteSpace s) -> $"startDate={Uri.EscapeDataString s}"
                          | _ -> ()
                          match endDate with
                          | Some e when not (String.IsNullOrWhiteSpace e) -> $"endDate={Uri.EscapeDataString e}"
                          | _ -> ()
                          match overrideBalance with
                          | Some o when not (String.IsNullOrWhiteSpace o) -> $"overrideBalance={Uri.EscapeDataString o}"
                          | _ -> ()
                          for ex in excludes do
                              if not (String.IsNullOrWhiteSpace ex) then
                                  $"exclude={Uri.EscapeDataString ex}"
                          match tmpJsonOpt with
                          | Some t -> $"tmp={Uri.EscapeDataString t}"
                          | None -> () ]
                    let path =
                        if List.isEmpty queryParts then "/api/v1/forecast"
                        else "/api/v1/forecast?" + String.concat "&" queryParts

                    let baseUrl = getBaseUrl ()
                    let client = FoxyBalanceClient(baseUrl)
                    let! result = client.GetResourceAsync(Codecs.forecastDtoDecoder, path)

                    match result with
                    | Error e ->
                        printfn "Error: %s" e
                        return ExitCodes.generalError
                    | Ok resource ->
                        if jsonFlag then
                            printHalResourceJson (Codecs.forecastDtoEncoder, resource)
                        else
                            printForecastWithLinks resource
                        return ExitCodes.success
            }
            |> Async.RunSynchronously

        command "view" {
            description "View a cashflow forecast for a date range"
            inputs context
            addInputs [ startOpt; endOpt; overrideBalanceOpt; excludeOpt; tempOpt; jsonOpt ]
            setAction action
        }

    /// Build the `forecast` parent command.
    let buildCommand : System.CommandLine.Command =
        command "forecast" {
            description "Forecast cashflow for a date range"
            inputs context
            helpAction
            addCommands [ viewCommand ]
        }
