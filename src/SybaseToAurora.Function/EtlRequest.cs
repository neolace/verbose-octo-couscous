using System.Text.Json.Serialization;

namespace SybaseToAurora.Function;

/// <summary>
/// Invocation payload. EventBridge Scheduler sends <c>scheduledTime</c> and <c>executionId</c>
/// (context attributes); operators invoking manually may set <c>runDate</c> and <c>force</c>.
/// </summary>
public sealed record EtlRequest
{
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("scheduledTime")] public DateTimeOffset? ScheduledTime { get; init; }
    [JsonPropertyName("executionId")] public string? ExecutionId { get; init; }
    [JsonPropertyName("runDate")] public DateOnly? RunDate { get; init; }
    [JsonPropertyName("force")] public bool Force { get; init; }

    /// <summary>Idempotency key: explicit run date, else the scheduled time's UTC date, else today (UTC).</summary>
    public DateOnly ResolveRunDate(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (RunDate is { } explicitDate)
        {
            return explicitDate;
        }

        var instant = ScheduledTime ?? clock.GetUtcNow();
        return DateOnly.FromDateTime(instant.UtcDateTime);
    }

    public string ResolveTrigger() =>
        string.Equals(Source, "scheduler", StringComparison.OrdinalIgnoreCase) ? "scheduler" : "manual";
}

public sealed record EtlResponse(
    Guid RunId,
    DateOnly RunDate,
    string Status,
    long RowsRead,
    long RowsInserted,
    long RowsDuplicate,
    long DurationMs);
