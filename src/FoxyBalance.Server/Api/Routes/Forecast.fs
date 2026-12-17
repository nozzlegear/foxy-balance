namespace FoxyBalance.Server.Api.Routes

open System
open Giraffe
open Microsoft.Extensions.DependencyInjection
open FoxyBalance.Server.Api
open FoxyBalance.Server.Api.Domain
open FoxyBalance.Server.Api.Responses
open FoxyBalance.Server.Models.ViewModels
open FoxyBalance.Server.Services

module Forecast =

    /// Convert the shared forecast view model into the display-ready API DTO.
    /// Income/bills totals come from the shared summarize so the API and the web
    /// /forecast page can never disagree.
    let fromForecast (model : ForecastViewModel) : ForecastDto =
        let incomeTotal, billsTotal = ForecastService.summarize model.Rows
        let projectedBalance =
            if List.isEmpty model.Rows then 0M
            else (List.last model.Rows).RunningBalance
        { StartDate = model.StartDateStr
          EndDate = model.EndDateStr
          StartingBalance = model.StartingBalance
          IncomeTotal = incomeTotal
          BillsTotal = billsTotal
          ProjectedBalance = projectedBalance
          Rows =
            model.Rows
            |> List.map (fun r ->
                { Date = Format.date r.Date
                  Label = r.Label
                  Description = r.Description
                  Amount = r.Amount
                  RunningBalance = r.RunningBalance
                  EventId = r.EventId
                  Excluded = r.IsToggledOff
                  Temporary = r.IsTemporary })
          Chart =
            { Dates = model.ChartDates
              Balances = model.ChartBalances } }

    /// GET /api/v1/forecast?startDate=&endDate=&exclude=&overrideBalance=&tmp=
    /// Predict cashflow for a date range. Defaults to today → today+30d.
    /// `exclude` is repeatable (per-occurrence event ids, e.g. t123 or r45-2026-12-20).
    /// `tmp` is a JSON array of temporary recurring transactions (shared codec).
    let getForecastHandler: HttpHandler =
        Middleware.withApiSession (fun session next ctx ->
            task {
                let forecastService = ctx.RequestServices.GetRequiredService<ForecastService>()
                let today = DateTimeOffset.UtcNow

                // Read query params; fill defaults when absent.
                let startDateStr, endDateStr =
                    match ctx.TryGetQueryStringValue "startDate", ctx.TryGetQueryStringValue "endDate" with
                    | Some s, Some e -> s, e
                    | _ ->
                        let s = Format.date today
                        let e = Format.date (today.AddDays(30.0))
                        s, e

                match ForecastService.validate startDateStr endDateStr today with
                | Error msg ->
                    return! ApiRouteUtils.validationError msg next ctx
                | Ok parsed ->
                    // Repeated query params: exclude (deny-list of event ids).
                    let excludeValues =
                        ctx.Request.Query.["exclude"]
                        |> Seq.toList
                        |> List.filter (System.String.IsNullOrWhiteSpace >> not)
                    let excludedEventIds =
                        if List.isEmpty excludeValues then None
                        else Some (Set.ofList excludeValues)

                    // Starting-balance override: empty/absent → None; invalid → None (silently ignored).
                    let overrideBalanceStr = ctx.TryGetQueryStringValue "overrideBalance" |> Option.defaultValue ""
                    let overrideBalance =
                        if System.String.IsNullOrWhiteSpace overrideBalanceStr then None
                        else
                            match System.Decimal.TryParse overrideBalanceStr with
                            | true, v -> Some v
                            | false, _ -> None

                    // Temp items via the shared codec; unparseable JSON → empty list.
                    let tmpJson = ctx.TryGetQueryStringValue "tmp" |> Option.defaultValue ""
                    let tmpItems = ForecastService.deserializeTempItems tmpJson

                    let! model =
                        forecastService.BuildForecastAsync(
                            session.UserId, parsed.StartDate, parsed.EndDate,
                            ?excludedEventIds = excludedEventIds,
                            ?overrideStartingBalance = overrideBalance,
                            temporaryRecurringTransactions = tmpItems)

                    let data = fromForecast model

                    let queryString =
                        match ctx.Request.QueryString.Value with
                        | null -> ""
                        | v -> v.TrimStart('?')

                    let halResponse = HalBuilder.resource data (HalBuilder.forecastLinks queryString)

                    return! ApiRouteUtils.halJson halResponse next ctx
            })
