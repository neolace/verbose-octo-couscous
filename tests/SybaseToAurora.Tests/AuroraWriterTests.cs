using Npgsql;
using SybaseToAurora.Function;
using SybaseToAurora.Function.Data;
using SybaseToAurora.Function.Options;
using SybaseToAurora.Function.Secrets;
using Xunit;

namespace SybaseToAurora.Tests;

public sealed class AuroraWriterTests
{
    private static readonly TargetColumn[] Target =
    [
        new("trade_id", "int4"),
        new("symbol", "varchar"),
        new("price", "numeric"),
    ];

    [Fact]
    public void MapColumns_MapsCaseInsensitivelyInSourceOrder()
    {
        var mapped = AuroraWriter.MapColumns(["PRICE", "Trade_Id", "symbol"], Target);
        Assert.Equal(["price", "trade_id", "symbol"], mapped.Select(c => c.Name));
    }

    [Fact]
    public void MapColumns_RejectsExtraSourceColumn() =>
        Assert.Throws<SchemaMismatchException>(() =>
            AuroraWriter.MapColumns(["trade_id", "symbol", "price", "unexpected"], Target));

    [Fact]
    public void MapColumns_RejectsMissingTargetColumn() =>
        Assert.Throws<SchemaMismatchException>(() => AuroraWriter.MapColumns(["trade_id", "symbol"], Target));

    [Theory]
    [InlineData("int4", 5L, 5)]
    [InlineData("int8", 5, 5L)]
    [InlineData("int2", 5, (short)5)]
    public void Coerce_ConvertsIntegralWidths(string pgType, object input, object expected) =>
        Assert.Equal(expected, AuroraWriter.Coerce(input, pgType));

    [Fact]
    public void Coerce_MarksTimestamptzAsUtc()
    {
        var value = (DateTime)AuroraWriter.Coerce(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), "timestamptz")!;
        Assert.Equal(DateTimeKind.Utc, value.Kind);
    }

    [Fact]
    public void Coerce_PassesNullThrough() => Assert.Null(AuroraWriter.Coerce(null, "int4"));

    [Theory]
    [InlineData("trades", "\"trades\"")]
    [InlineData("we\"ird", "\"we\"\"ird\"")]
    public void Quote_EscapesIdentifiers(string input, string expected) =>
        Assert.Equal(expected, AuroraWriter.Quote(input));

    [Fact]
    public void IsTransient_ClassifiesFailures()
    {
        Assert.True(EtlJob.IsTransient(new TimeoutException()));
        Assert.True(EtlJob.IsTransient(new InvalidOperationException("wrapper", new System.Net.Sockets.SocketException())));
        Assert.True(EtlJob.IsTransient(new PostgresException("deadlock", "ERROR", "ERROR", "40P01")));
        Assert.False(EtlJob.IsTransient(new PostgresException("unique", "ERROR", "ERROR", "23505")));
        Assert.False(EtlJob.IsTransient(new SchemaMismatchException("x")));
        Assert.False(EtlJob.IsTransient(new ReconciliationException("x")));
        Assert.False(EtlJob.IsTransient(new ConfigurationException("x")));
    }

    [Fact]
    public void SybaseConnectionString_RejectsInjection() =>
        Assert.Throws<ConfigurationException>(() => ConnectionFactory.BuildSybaseConnectionString(
            new DatabaseSecret { Host = "h", Username = "u", Password = "p;Database=master", Port = 5000 }));

    [Fact]
    public void SybaseConnectionString_DefaultsPort()
    {
        var cs = ConnectionFactory.BuildSybaseConnectionString(
            new DatabaseSecret { Host = "h", Username = "u", Password = "p", DbName = "db" });
        Assert.Contains("Port=5000;", cs, StringComparison.Ordinal);
    }

    [Fact]
    public void EtlRequest_ResolvesRunDate()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateOnly(2026, 11, 28), new EtlRequest().ResolveRunDate(clock));
        Assert.Equal(new DateOnly(2026, 11, 27), new EtlRequest
        {
            ScheduledTime = new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.FromHours(2)),
        }.ResolveRunDate(clock));
        Assert.Equal(new DateOnly(2025, 1, 1), new EtlRequest { RunDate = new DateOnly(2025, 1, 1) }.ResolveRunDate(clock));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
