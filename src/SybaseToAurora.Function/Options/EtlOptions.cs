using System.Globalization;
using System.Text.RegularExpressions;

namespace SybaseToAurora.Function.Options;

/// <summary>
/// Non-secret runtime configuration, read from Lambda environment variables (set by the CDK stack).
/// Secrets (credentials) are never passed via environment variables; only their ARNs are.
/// </summary>
public sealed partial record EtlOptions
{
    public required string SourceQuery { get; init; }

    /// <summary>Fully-qualified target table, e.g. <c>etl.trades</c>.</summary>
    public required string TargetTable { get; init; }

    public string? SybaseSecretArn { get; init; }
    public string? AuroraSecretArn { get; init; }

    /// <summary>Full connection-string overrides. Used locally only; take precedence over secrets.</summary>
    public string? SybaseConnectionOverride { get; init; }
    public string? AuroraConnectionOverride { get; init; }

    public int SybaseCommandTimeoutSeconds { get; init; } = 600;
    public int AuroraCommandTimeoutSeconds { get; init; } = 300;

    /// <summary>Path to the RDS CA bundle used for <c>SSL Mode=VerifyFull</c>.</summary>
    public string? AuroraRootCertificatePath { get; init; }

    /// <summary>Maximum attempts (including the first) for transient failures.</summary>
    public int MaxAttempts { get; init; } = 3;

    public string SchemaName => TargetTable.Split('.')[0];
    public string TableName => TargetTable.Split('.')[1];

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}\\.[a-z_][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedIdentifier();

    public static EtlOptions FromEnvironment(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        var options = new EtlOptions
        {
            SourceQuery = Required(getEnv, "ETL_SOURCE_QUERY"),
            TargetTable = Required(getEnv, "ETL_TARGET_TABLE"),
            SybaseSecretArn = getEnv("ETL_SYBASE_SECRET_ARN"),
            AuroraSecretArn = getEnv("ETL_AURORA_SECRET_ARN"),
            SybaseConnectionOverride = getEnv("ETL_SYBASE_CONNECTION"),
            AuroraConnectionOverride = getEnv("ETL_AURORA_CONNECTION"),
            SybaseCommandTimeoutSeconds = Int(getEnv, "ETL_SYBASE_COMMAND_TIMEOUT_SECONDS", 600),
            AuroraCommandTimeoutSeconds = Int(getEnv, "ETL_AURORA_COMMAND_TIMEOUT_SECONDS", 300),
            AuroraRootCertificatePath = getEnv("ETL_AURORA_ROOT_CERT_PATH"),
            MaxAttempts = Int(getEnv, "ETL_MAX_ATTEMPTS", 3),
        };

        options.Validate();
        return options;
    }

    public void Validate()
    {
        if (!QualifiedIdentifier().IsMatch(TargetTable))
        {
            throw new ConfigurationException(
                $"ETL_TARGET_TABLE '{TargetTable}' must be a lower-case 'schema.table' identifier.");
        }

        if (string.IsNullOrWhiteSpace(SybaseConnectionOverride) && string.IsNullOrWhiteSpace(SybaseSecretArn))
        {
            throw new ConfigurationException("Set ETL_SYBASE_SECRET_ARN (or ETL_SYBASE_CONNECTION locally).");
        }

        if (string.IsNullOrWhiteSpace(AuroraConnectionOverride) && string.IsNullOrWhiteSpace(AuroraSecretArn))
        {
            throw new ConfigurationException("Set ETL_AURORA_SECRET_ARN (or ETL_AURORA_CONNECTION locally).");
        }

        if (MaxAttempts is < 1 or > 10)
        {
            throw new ConfigurationException("ETL_MAX_ATTEMPTS must be between 1 and 10.");
        }
    }

    private static string Required(Func<string, string?> getEnv, string name)
    {
        var value = getEnv(name);
        return string.IsNullOrWhiteSpace(value)
            ? throw new ConfigurationException($"Required environment variable {name} is not set.")
            : value.Trim();
    }

    private static int Int(Func<string, string?> getEnv, string name, int fallback)
    {
        var raw = getEnv(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : throw new ConfigurationException($"{name} must be a positive integer (got '{raw}').");
    }
}

public sealed class ConfigurationException(string message) : Exception(message);
