// Runs the real EtlJob against the local docker-compose databases.
//
//   dotnet run --project src/SybaseToAurora.LocalRunner -- [--env local/.env] [--force] [--run-date 2026-11-27]
//
// Uses connection-string overrides (ETL_SYBASE_CONNECTION / ETL_AURORA_CONNECTION), so no AWS access is needed.
using System.Globalization;
using System.Text.Json;
using SybaseToAurora.Function;
using SybaseToAurora.Function.Options;
using SybaseToAurora.Function.Secrets;

var envFile = ArgValue(args, "--env") ?? Path.Combine("local", ".env");
var settings = LoadEnvFile(envFile);

string? GetSetting(string name) =>
    Environment.GetEnvironmentVariable(name) ?? (settings.TryGetValue(name, out var v) ? v : null);

var request = new EtlRequest
{
    Source = "manual",
    Force = args.Contains("--force"),
    RunDate = ArgValue(args, "--run-date") is { } d
        ? DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)
        : null,
};

var options = EtlOptions.FromEnvironment(GetSetting);
var job = new EtlJob(options, new ConnectionFactory(options, secretsManager: null), new ConsoleObserver(), TimeProvider.System);

using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
try
{
    var response = await job.RunAsync(request, cts.Token);
    Console.WriteLine(JsonSerializer.Serialize(response, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception ex)
{
    await Console.Error.WriteLineAsync($"Run failed: {ex.GetType().Name}: {ex.Message}");
    return 1;
}

static string? ArgValue(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static Dictionary<string, string> LoadEnvFile(string path)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    if (!File.Exists(path))
    {
        return result;
    }

    foreach (var raw in File.ReadAllLines(path))
    {
        var line = raw.Trim();
        if (line.Length == 0 || line.StartsWith('#'))
        {
            continue;
        }

        var eq = line.IndexOf('=', StringComparison.Ordinal);
        if (eq > 0)
        {
            result[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
    }

    return result;
}

internal sealed class ConsoleObserver : IEtlObserver
{
    public void Info(string message, object? data = null) =>
        Console.WriteLine(data is null ? $"[info] {message}" : $"[info] {message} {JsonSerializer.Serialize(data)}");

    public void Warn(string message, Exception? exception = null) =>
        Console.WriteLine($"[warn] {message} {exception?.Message}");

    public void Completed(EtlResponse response) => Console.WriteLine("[info] Run succeeded");

    public void Failed(Exception exception) => Console.WriteLine($"[error] Run failed: {exception.Message}");
}
