using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Polly;
using Polly.Retry;
using SybaseToAurora.Function.Audit;
using SybaseToAurora.Function.Data;
using SybaseToAurora.Function.Options;
using SybaseToAurora.Function.Secrets;

namespace SybaseToAurora.Function;

/// <summary>Observer hooks so the job stays free of Lambda/Powertools specifics (and testable).</summary>
public interface IEtlObserver
{
    void Info(string message, object? data = null);
    void Warn(string message, Exception? exception = null);
    void Completed(EtlResponse response);
    void Failed(Exception exception);
}

/// <summary>
/// One ETL run: idempotency check → stream Sybase → hash → COPY → dedup insert → audit,
/// with whole-attempt retries on transient faults. Each attempt is all-or-nothing.
/// </summary>
public sealed class EtlJob(EtlOptions options, ConnectionFactory connections, IEtlObserver observer, TimeProvider clock)
{
    public async Task<EtlResponse> RunAsync(EtlRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stopwatch = Stopwatch.StartNew();
        var run = new RunContext(
            RunId: Guid.CreateVersion7(),
            RunDate: request.ResolveRunDate(clock),
            TargetTable: options.TargetTable,
            TriggerSource: request.ResolveTrigger(),
            ExecutionId: request.ExecutionId,
            QuerySha256: Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(options.SourceQuery))));

        observer.Info("Run starting", new { run.RunId, run.RunDate, run.TargetTable, run.TriggerSource, request.Force });

        var auroraConnectionString = await connections.GetAuroraConnectionStringAsync(ct).ConfigureAwait(false);

        await using (var conn = new NpgsqlConnection(auroraConnectionString))
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            var outcome = await RunAuditRepository.TryStartAsync(conn, run, request.Force, ct).ConfigureAwait(false);
            if (outcome == RunStartOutcome.AlreadySucceeded)
            {
                var skipped = new EtlResponse(run.RunId, run.RunDate, "SKIPPED", 0, 0, 0, stopwatch.ElapsedMilliseconds);
                observer.Info("Run date already loaded; skipping (invoke with force=true to reload)", skipped);
                return skipped;
            }
        }

        try
        {
            var result = await BuildRetryPipeline()
                .ExecuteAsync(async token => await LoadOnceAsync(run, stopwatch, token).ConfigureAwait(false), ct)
                .ConfigureAwait(false);

            var response = new EtlResponse(
                run.RunId, run.RunDate, "SUCCEEDED", result.RowsRead, result.RowsInserted, result.RowsDuplicate,
                stopwatch.ElapsedMilliseconds);
            observer.Completed(response);
            return response;
        }
        catch (Exception ex)
        {
            observer.Failed(ex);
            await TryRecordFailureAsync(auroraConnectionString, run.RunId, ex, stopwatch.ElapsedMilliseconds)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task<LoadResult> LoadOnceAsync(RunContext run, Stopwatch stopwatch, CancellationToken ct)
    {
        // Re-resolved per attempt so a retry after an auth failure picks up a rotated secret.
        var auroraConnectionString = await connections.GetAuroraConnectionStringAsync(ct).ConfigureAwait(false);
        var sybaseConnectionString = await connections.GetSybaseConnectionStringAsync(ct).ConfigureAwait(false);

        await using var aurora = new NpgsqlConnection(auroraConnectionString);
        await aurora.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await aurora.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var source = await SybaseReader
            .OpenAsync(sybaseConnectionString, options.SourceQuery, options.SybaseCommandTimeoutSeconds, ct)
            .ConfigureAwait(false);

        var result = await AuroraWriter
            .LoadAsync(aurora, tx, source.Reader, options.SchemaName, options.TableName, run.RunId, ct)
            .ConfigureAwait(false);

        await RunAuditRepository.MarkSucceededAsync(aurora, tx, run.RunId, result, stopwatch.ElapsedMilliseconds, ct)
            .ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private ResiliencePipeline BuildRetryPipeline() =>
        new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = options.MaxAttempts - 1,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromSeconds(2),
                MaxDelay = TimeSpan.FromSeconds(30),
                ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransient),
                OnRetry = args =>
                {
                    if (args.Outcome.Exception is PostgresException { SqlState: "28P01" })
                    {
                        ConnectionFactory.Invalidate();
                    }

                    observer.Warn($"Transient failure on attempt {args.AttemptNumber + 1}; retrying in {args.RetryDelay}", args.Outcome.Exception);
                    return ValueTask.CompletedTask;
                },
            })
            .Build();

    /// <summary>Faults worth retrying: network blips, failover, deadlocks, serialization, auth after rotation.</summary>
    internal static bool IsTransient(Exception ex) => ex switch
    {
        SchemaMismatchException or ReconciliationException or ConfigurationException => false,
        PostgresException pg => pg.SqlState is "40001" or "40P01" or "57P01" or "57P02" or "57P03" or "08006" or "08001" or "28P01",
        NpgsqlException npg => npg.IsTransient,
        AdoNetCore.AseClient.AseException ase => ase.Errors.Cast<AdoNetCore.AseClient.AseError>()
            .Any(e => e.MessageNumber is 1205 /* deadlock */ or 30046 /* connection lost */),
        SocketException or TimeoutException or IOException => true,
        _ when ex.InnerException is not null => IsTransient(ex.InnerException),
        _ => false,
    };

    private async Task TryRecordFailureAsync(string connectionString, Guid runId, Exception error, long durationMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync(cts.Token).ConfigureAwait(false);
            await RunAuditRepository.MarkFailedAsync(conn, runId, error, durationMs, cts.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Never mask the original failure with an audit failure.
        catch (Exception auditError)
#pragma warning restore CA1031
        {
            observer.Warn("Could not record FAILED status in etl.run_audit", auditError);
        }
    }
}
