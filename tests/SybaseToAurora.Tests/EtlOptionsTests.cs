using SybaseToAurora.Function.Options;
using Xunit;

namespace SybaseToAurora.Tests;

public sealed class EtlOptionsTests
{
    private static Func<string, string?> Env(Dictionary<string, string> values) =>
        name => values.TryGetValue(name, out var v) ? v : null;

    private static Dictionary<string, string> Valid() => new()
    {
        ["ETL_SOURCE_QUERY"] = "select 1 as a",
        ["ETL_TARGET_TABLE"] = "etl.trades",
        ["ETL_SYBASE_SECRET_ARN"] = "arn:aws:secretsmanager:eu-west-1:123456789012:secret:sybase",
        ["ETL_AURORA_SECRET_ARN"] = "arn:aws:secretsmanager:eu-west-1:123456789012:secret:aurora",
    };

    [Fact]
    public void FromEnvironment_ParsesValidConfiguration()
    {
        var options = EtlOptions.FromEnvironment(Env(Valid()));
        Assert.Equal("etl", options.SchemaName);
        Assert.Equal("trades", options.TableName);
        Assert.Equal(3, options.MaxAttempts);
    }

    [Theory]
    [InlineData("trades")]
    [InlineData("etl.trades; drop table x")]
    [InlineData("ETL.Trades")]
    [InlineData("etl.\"trades\"")]
    public void FromEnvironment_RejectsUnsafeTargetTable(string table)
    {
        var env = Valid();
        env["ETL_TARGET_TABLE"] = table;
        Assert.Throws<ConfigurationException>(() => EtlOptions.FromEnvironment(Env(env)));
    }

    [Theory]
    [InlineData("ETL_SOURCE_QUERY")]
    [InlineData("ETL_TARGET_TABLE")]
    [InlineData("ETL_SYBASE_SECRET_ARN")]
    [InlineData("ETL_AURORA_SECRET_ARN")]
    public void FromEnvironment_RequiresSettings(string missing)
    {
        var env = Valid();
        env.Remove(missing);
        Assert.Throws<ConfigurationException>(() => EtlOptions.FromEnvironment(Env(env)));
    }

    [Fact]
    public void FromEnvironment_AcceptsConnectionOverridesInsteadOfSecrets()
    {
        var env = Valid();
        env.Remove("ETL_SYBASE_SECRET_ARN");
        env.Remove("ETL_AURORA_SECRET_ARN");
        env["ETL_SYBASE_CONNECTION"] = "Data Source=localhost";
        env["ETL_AURORA_CONNECTION"] = "Host=localhost";
        Assert.NotNull(EtlOptions.FromEnvironment(Env(env)));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("11")]
    public void FromEnvironment_RejectsBadMaxAttempts(string value)
    {
        var env = Valid();
        env["ETL_MAX_ATTEMPTS"] = value;
        Assert.Throws<ConfigurationException>(() => EtlOptions.FromEnvironment(Env(env)));
    }
}
