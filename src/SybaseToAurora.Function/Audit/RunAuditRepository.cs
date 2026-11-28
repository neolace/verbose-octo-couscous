using Npgsql;

namespace SybaseToAurora.Function.Audit;

public enum RunStartOutcome
{
    Started,
    AlreadySucceeded,
}

/// <summary>
/// Persists one <c>etl.run_audit</c> row per run. The audit row is the idempotency record:
/// a run date with a SUCCEEDED row is not loaded again unless the caller forces it.
/// </summary>
public static class RunAuditRepository
{
    /// <summary>
    /// Records the start of a run. Serialised per (table, date) by a transaction-scoped advisory
    /// lock so two concurrent invocations can never both pass the idempotency check.
    /// </summary>
    public static async Task<RunStartOutcome> TryStartAsync(
        NpgsqlConnection connection, RunContext run, bool force, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(run);

        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var lockCmd = new NpgsqlCommand(
                         "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, tx))
        {
            lockCmd.Parameters.AddWithValue("key", $"{run.TargetTable}|{run.RunDate:yyyy-MM-dd}");
            await lockCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (!force)
        {
            await using var check = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1 FROM etl.run_audit
                    WHERE target_table = @table AND run_date = @date AND status = 'SUCCEEDED')
                """, connection, tx);
            check.Parameters.AddWithValue("table", run.TargetTable);
            check.Parameters.AddWithValue("date", run.RunDate);
            var exists = (bool)(await check.ExecuteScalarAsync(ct).ConfigureAwait(false))!;

            if (exists)
            {
                await InsertAsync(connection, tx, run, "SKIPPED", ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return RunStartOutcome.AlreadySucceeded;
            }
        }

        await InsertAsync(connection, tx, run, "STARTED", ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return RunStartOutcome.Started;
    }

    /// <summary>Marks the run SUCCEEDED inside the caller's load transaction (atomic with the data).</summary>
    public static async Task MarkSucceededAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid runId, LoadResult result, long durationMs,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);

        await using var cmd = new NpgsqlCommand(
            """
            UPDATE etl.run_audit
               SET status = 'SUCCEEDED', rows_read = @read, rows_staged = @staged,
                   rows_inserted = @inserted, rows_duplicate = @duplicate,
                   finished_at = now(), duration_ms = @duration
             WHERE run_id = @run_id
            """, connection, tx);
        cmd.Parameters.AddWithValue("read", result.RowsRead);
        cmd.Parameters.AddWithValue("staged", result.RowsStaged);
        cmd.Parameters.AddWithValue("inserted", result.RowsInserted);
        cmd.Parameters.AddWithValue("duplicate", result.RowsDuplicate);
        cmd.Parameters.AddWithValue("duration", durationMs);
        cmd.Parameters.AddWithValue("run_id", runId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Best-effort failure record, written on a fresh connection after the load rolled back.</summary>
    public static async Task MarkFailedAsync(
        NpgsqlConnection connection, Guid runId, Exception error, long durationMs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(error);

        await using var cmd = new NpgsqlCommand(
            """
            UPDATE etl.run_audit
               SET status = 'FAILED', error_type = @type, error_message = @message,
                   finished_at = now(), duration_ms = @duration
             WHERE run_id = @run_id AND status = 'STARTED'
            """, connection);
        cmd.Parameters.AddWithValue("type", error.GetType().FullName ?? error.GetType().Name);
        // Messages can be long; never include connection strings (Npgsql/ASE do not put them in messages).
        cmd.Parameters.AddWithValue("message", Truncate(error.Message, 2000));
        cmd.Parameters.AddWithValue("duration", durationMs);
        cmd.Parameters.AddWithValue("run_id", runId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task InsertAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, RunContext run, string status, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO etl.run_audit
                (run_id, run_date, target_table, status, trigger_source, execution_id, query_sha256, finished_at)
            VALUES (@run_id, @date, @table, @status, @trigger, @execution_id, @query_sha,
                    CASE WHEN @status = 'SKIPPED' THEN now() END)
            """, connection, tx);
        cmd.Parameters.AddWithValue("run_id", run.RunId);
        cmd.Parameters.AddWithValue("date", run.RunDate);
        cmd.Parameters.AddWithValue("table", run.TargetTable);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("trigger", run.TriggerSource);
        cmd.Parameters.AddWithValue("execution_id", (object?)run.ExecutionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("query_sha", run.QuerySha256);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

public sealed record RunContext(
    Guid RunId,
    DateOnly RunDate,
    string TargetTable,
    string TriggerSource,
    string? ExecutionId,
    string QuerySha256);

public sealed record LoadResult(long RowsRead, long RowsStaged, long RowsInserted)
{
    public long RowsDuplicate => RowsStaged - RowsInserted;
}
