using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.SecretsManager;
using AWS.Lambda.Powertools.Logging;
using AWS.Lambda.Powertools.Metrics;
using AWS.Lambda.Powertools.Tracing;
using SybaseToAurora.Function.Options;
using SybaseToAurora.Function.Secrets;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace SybaseToAurora.Function;

/// <summary>
/// Lambda entry point. Handler string:
/// <c>SybaseToAurora.Function::SybaseToAurora.Function.Function::HandleAsync</c>.
/// Service name and metrics namespace come from POWERTOOLS_SERVICE_NAME / POWERTOOLS_METRICS_NAMESPACE.
/// </summary>
public sealed class Function
{
    /// <summary>Stop work this long before the Lambda hard timeout so failure can be recorded.</summary>
    private static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(30);

    // Created once per execution environment and reused across warm invocations.
    private static readonly Lazy<EtlOptions> Options = new(() => EtlOptions.FromEnvironment());
    private static readonly Lazy<IAmazonSecretsManager> SecretsManager = new(() => new AmazonSecretsManagerClient());

#pragma warning disable CA1822 // Lambda's reflection-based handler binding expects an instance method here.
    [Logging(LogEvent = false, CorrelationIdPath = "/executionId")]
    [Metrics(CaptureColdStart = true)]
    [Tracing(CaptureMode = TracingCaptureMode.ResponseAndError)]
    public async Task<EtlResponse> HandleAsync(EtlRequest request, ILambdaContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        request ??= new EtlRequest();

        var options = Options.Value;
        var connections = new ConnectionFactory(options, SecretsManager.Value);
        var job = new EtlJob(options, connections, new PowertoolsObserver(), TimeProvider.System);

        var budget = context.RemainingTime - SafetyMargin;
        using var cts = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.FromSeconds(1));

        return await job.RunAsync(request, cts.Token).ConfigureAwait(false);
    }
#pragma warning restore CA1822

    private sealed class PowertoolsObserver : IEtlObserver
    {
        public void Info(string message, object? data = null)
        {
            if (data is null)
            {
                Logger.LogInformation(message);
                return;
            }

            Logger.AppendKey("details", data);
            Logger.LogInformation(message);
            Logger.RemoveKeys("details");
        }

        public void Warn(string message, Exception? exception = null) => Logger.LogWarning(exception, message);

        public void Completed(EtlResponse response)
        {
            Metrics.AddMetric("RowsRead", response.RowsRead, MetricUnit.Count);
            Metrics.AddMetric("RowsInserted", response.RowsInserted, MetricUnit.Count);
            Metrics.AddMetric("RowsDuplicate", response.RowsDuplicate, MetricUnit.Count);
            Metrics.AddMetric("DurationMs", response.DurationMs, MetricUnit.Milliseconds);
            Metrics.AddMetric("RunSucceeded", 1, MetricUnit.Count);
            Info("Run succeeded", response);
        }

        public void Failed(Exception exception)
        {
            Metrics.AddMetric("RunFailed", 1, MetricUnit.Count);
            Logger.LogError(exception, "Run failed");
        }
    }
}
