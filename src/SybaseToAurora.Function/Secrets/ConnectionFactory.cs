using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Npgsql;
using SybaseToAurora.Function.Options;

namespace SybaseToAurora.Function.Secrets;

/// <summary>Shape of an RDS-style Secrets Manager secret (also used for the Sybase secret).</summary>
internal sealed record DatabaseSecret
{
    [JsonPropertyName("username")] public required string Username { get; init; }
    [JsonPropertyName("password")] public required string Password { get; init; }
    [JsonPropertyName("host")] public required string Host { get; init; }
    [JsonPropertyName("port")] public int Port { get; init; }
    [JsonPropertyName("dbname")] public string? DbName { get; init; }
}

/// <summary>
/// Builds connection strings from Secrets Manager (cached per execution environment, refreshed
/// on authentication failure so rotated secrets are picked up) or from local overrides.
/// Connection strings are never logged.
/// </summary>
public sealed class ConnectionFactory(EtlOptions options, IAmazonSecretsManager? secretsManager)
{
    private static readonly ConcurrentDictionary<string, DatabaseSecret> Cache = new(StringComparer.Ordinal);

    public async Task<string> GetSybaseConnectionStringAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.SybaseConnectionOverride))
        {
            return options.SybaseConnectionOverride;
        }

        var secret = await GetSecretAsync(options.SybaseSecretArn!, ct).ConfigureAwait(false);
        return BuildSybaseConnectionString(secret);
    }

    internal static string BuildSybaseConnectionString(DatabaseSecret secret)
    {
        // The ASE driver's connection-string parser has no quoting support, so reject values that
        // would inject extra keywords rather than silently connecting with the wrong settings.
        foreach (var (name, value) in new[]
                 {
                     ("host", secret.Host), ("username", secret.Username),
                     ("password", secret.Password), ("dbname", secret.DbName ?? string.Empty),
                 })
        {
            if (value.Contains(';', StringComparison.Ordinal) || value.Contains('=', StringComparison.Ordinal))
            {
                throw new ConfigurationException($"Sybase secret field '{name}' must not contain ';' or '='.");
            }
        }

        var port = secret.Port == 0 ? 5000 : secret.Port;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Data Source={secret.Host};Port={port};Database={secret.DbName};Uid={secret.Username};Pwd={secret.Password};ApplicationName=sybase-aurora-etl;Pooling=true;LoginTimeOut=15;ConnectionIdleTimeout=60;EncryptPassword=1;");
    }

    public async Task<string> GetAuroraConnectionStringAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.AuroraConnectionOverride))
        {
            return options.AuroraConnectionOverride;
        }

        var secret = await GetSecretAsync(options.AuroraSecretArn!, ct).ConfigureAwait(false);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = secret.Host,
            Port = secret.Port == 0 ? 5432 : secret.Port,
            Database = secret.DbName ?? "postgres",
            Username = secret.Username,
            Password = secret.Password,
            ApplicationName = "sybase-aurora-etl",
            SslMode = SslMode.VerifyFull,
            RootCertificate = options.AuroraRootCertificatePath,
            Timeout = 15,
            CommandTimeout = options.AuroraCommandTimeoutSeconds,
            // Always connect to the writer; fail fast during failover and let the retry policy reconnect.
            TargetSessionAttributes = "read-write",
            Pooling = true,
        };
        return builder.ConnectionString;
    }

    /// <summary>Drops cached secrets so the next call re-reads them (e.g. after rotation).</summary>
    public static void Invalidate() => Cache.Clear();

    private async Task<DatabaseSecret> GetSecretAsync(string arn, CancellationToken ct)
    {
        if (Cache.TryGetValue(arn, out var cached))
        {
            return cached;
        }

        if (secretsManager is null)
        {
            throw new ConfigurationException("Secrets Manager client is required when no connection override is set.");
        }

        var response = await secretsManager
            .GetSecretValueAsync(new GetSecretValueRequest { SecretId = arn }, ct)
            .ConfigureAwait(false);

        var secret = JsonSerializer.Deserialize(response.SecretString, SecretJsonContext.Default.DatabaseSecret)
            ?? throw new ConfigurationException(string.Create(
                CultureInfo.InvariantCulture, $"Secret {arn} is empty or not valid JSON."));

        Cache[arn] = secret;
        return secret;
    }
}

[JsonSerializable(typeof(DatabaseSecret))]
internal sealed partial class SecretJsonContext : JsonSerializerContext;
