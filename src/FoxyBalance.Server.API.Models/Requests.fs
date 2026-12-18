namespace FoxyBalance.Server.Api.Requests

/// Token exchange request
[<CLIMutable>]
type TokenExchangeRequest = { ApiKey: string; ApiSecret: string }

/// Token refresh request
[<CLIMutable>]
type TokenRefreshRequest = { RefreshToken: string }

/// Transaction request for API
[<CLIMutable>]
type ApiTransactionRequest =
    { Name: string
      Amount: string
      Date: string
      ClearDate: string
      TransactionType: string
      CheckNumber: string }

/// Recurring transaction request for API
[<CLIMutable>]
type ApiRecurringTransactionRequest =
    { Name: string
      Amount: string
      WeekOfMonth: string option
      DayOfWeek: string option
      ScheduleType: string option    // "week" | "date" | "interval"
      DayOfMonth: string option      // 1-31 (when ScheduleType = "date")
      ApplyDate: string option       // "early" | "late" (when day may not exist)
      ByIntervalCount: string option // New: interval count
      ByIntervalUnit: string option  // New: "day" | "week" | "month"
      ByIntervalStartDate: string option // New: yyyy-MM-dd, required when ScheduleType = "interval"
      ByIntervalEndDate: string option   // yyyy-MM-dd, optional inclusive end when ScheduleType = "interval"
      Type: string option }

/// Match execution request
[<CLIMutable>]
type ApiMatchRequest = { TransactionId: int64; RecurringTransactionId: int64 }

/// Bulk import request
[<CLIMutable>]
type ApiBulkImportRequest =
    { Format: string; Transactions: string }
