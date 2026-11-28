using AdoNetCore.AseClient;
using Npgsql;
using SybaseToAurora.Function;
using SybaseToAurora.Function.Options;
using SybaseToAurora.Function.Secrets;
using Xunit;

namespace SybaseToAurora.IntegrationTests;

/// <summary>
/// Requires the docker-compose stack (local/docker-compose.yml) to be running and seeded.
/// Skipped automatically unless ETL_INTEGRATION=1. Tests share one database, so they run sequentially.
/// </summary>
[Collection("database")]
public sealed class EndToEndTests : IAsyncLifetime
{
    private const string SybaseCs = "Data Source=localhost;Port=5000;Database=tradedb;Uid=sa;Pwd=myPassword;";
    private const string AuroraCs = "Host=localhost;Port=5432;Database=etl;Username=etl_app;Password=etl_app_local;SSL Mode=Disable";
    private const string AdminCs = "Host=localhost;Port=5432;Database=etl;Username=postgres;Password=postgres;SSL Mode=Disable";

    private static readonly bool Enabled = Environment.GetEnvironmentVariable("ETL_INTEGRATION") == "1";

    private static EtlJob CreateJob() => CreateJob(
        "select trade_id, symbol, quantity, price, trade_date, counterparty from trades");

    private static EtlJob CreateJob(string query)
    {
        var options = new EtlOptions
        {
            SourceQuery = query,
            TargetTable = "etl.trades",
            SybaseConnectionOverride = SybaseCs,
            AuroraConnectionOverride = AuroraCs,
            MaxAttempts = 1,
        };
        return new EtlJob(options, new ConnectionFactory(options, null), new NullObserver(), TimeProvider.System);
    }

    public async ValueTask InitializeAsync()
    {
        if (!Enabled)
        {
            return;
        }

        await ExecPostgresAsync("TRUNCATE etl.trades; DELETE FROM etl.run_audit;");
        await ExecSybaseAsync("delete from trades where trade_id >= 100");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FirstRun_LoadsAllRows_SecondForcedRun_InsertsNothing_NewRow_InsertsOne()
    {
        Assert.SkipUnless(Enabled, "Set ETL_INTEGRATION=1 with docker-compose running.");
        var ct = TestContext.Current.CancellationToken;

        var first = await CreateJob().RunAsync(new EtlRequest { Source = "manual" }, ct);
        Assert.Equal("SUCCEEDED", first.Status);
        Assert.Equal(5, first.RowsRead);
        Assert.Equal(5, first.RowsInserted);

        var skipped = await CreateJob().RunAsync(new EtlRequest { Source = "manual" }, ct);
        Assert.Equal("SKIPPED", skipped.Status);

        var forced = await CreateJob().RunAsync(new EtlRequest { Source = "manual", Force = true }, ct);
        Assert.Equal("SUCCEEDED", forced.Status);
        Assert.Equal(5, forced.RowsRead);
        Assert.Equal(0, forced.RowsInserted);
        Assert.Equal(5, forced.RowsDuplicate);

        await ExecSybaseAsync("insert into trades values (100, 'NFLX', 1, 1.0, '2026-11-28 09:00:00', null)");
        var incremental = await CreateJob().RunAsync(new EtlRequest { Source = "manual", Force = true }, ct);
        Assert.Equal(6, incremental.RowsRead);
        Assert.Equal(1, incremental.RowsInserted);

        Assert.Equal(6L, await ScalarPostgresAsync("SELECT count(*) FROM etl.trades"));
        Assert.Equal(3L, await ScalarPostgresAsync("SELECT count(*) FROM etl.run_audit WHERE status = 'SUCCEEDED'"));
    }

    [Fact]
    public async Task DuplicateRowsWithinOneRun_AreCollapsed()
    {
        Assert.SkipUnless(Enabled, "Set ETL_INTEGRATION=1 with docker-compose running.");
        var ct = TestContext.Current.CancellationToken;

        var job = CreateJob(
            "select trade_id, symbol, quantity, price, trade_date, counterparty from trades " +
            "union all select trade_id, symbol, quantity, price, trade_date, counterparty from trades");
        var result = await job.RunAsync(new EtlRequest { Source = "manual", Force = true }, ct);

        Assert.Equal(10, result.RowsRead);
        Assert.Equal(5, result.RowsInserted);
    }

    [Fact]
    public async Task SchemaMismatch_FailsRun_AndIsAudited()
    {
        Assert.SkipUnless(Enabled, "Set ETL_INTEGRATION=1 with docker-compose running.");
        var ct = TestContext.Current.CancellationToken;

        var job = CreateJob("select trade_id, symbol from trades");
        await Assert.ThrowsAnyAsync<Exception>(() => job.RunAsync(new EtlRequest { Source = "manual", Force = true }, ct));

        Assert.Equal(0L, await ScalarPostgresAsync("SELECT count(*) FROM etl.trades"));
        Assert.Equal(1L, await ScalarPostgresAsync("SELECT count(*) FROM etl.run_audit WHERE status = 'FAILED'"));
    }

    private static async Task ExecPostgresAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminCs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarPostgresAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminCs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecSybaseAsync(string sql)
    {
        await using var conn = new AseConnection(SybaseCs);
        await conn.OpenAsync();
        await using var cmd = new AseCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class NullObserver : IEtlObserver
    {
        public void Info(string message, object? data = null) { }
        public void Warn(string message, Exception? exception = null) { }
        public void Completed(EtlResponse response) { }
        public void Failed(Exception exception) { }
    }
}
