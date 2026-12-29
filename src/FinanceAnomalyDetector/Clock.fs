namespace FinanceAnomalyDetector

open System

/// Expenses carry the local time of the person who made them, so "today" and
/// "this month" follow the time zone of the account, not of the server.
module Clock =
    let tryZone (id: string) =
        if String.IsNullOrWhiteSpace id || id.Length > 64 then None
        else
            match TimeZoneInfo.TryFindSystemTimeZoneById id with
            | true, zone -> Some zone
            | _ -> None

    let inZone id (utc: DateTime) =
        match tryZone id with
        | Some zone -> TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone)
        | None -> DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)

    let now userId = inZone (Storage.getPreferences userId).TimeZone DateTime.UtcNow
