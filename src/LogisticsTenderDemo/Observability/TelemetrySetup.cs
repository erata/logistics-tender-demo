using System.Reflection;
using LogisticsTenderDemo.Services;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace LogisticsTenderDemo.Observability;

/// <summary>
/// OpenTelemetry for traces, metrics and logs. The instrumentation is always on, so tests and dotnet-counters
/// see the same data. Data leaves the process only when OTEL_EXPORTER_OTLP_ENDPOINT is set, for example to the
/// OpenTelemetry Collector in compose.observability.yaml. Everything else follows the standard OTEL_* variables.
/// See docs/observability.md.
/// </summary>
public static class TelemetrySetup
{
    public const string DefaultServiceName = "logistics-tender-demo";
    public const string EndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>Probes would otherwise produce a trace every few seconds and hide the real requests.</summary>
    private static readonly string[] UntracedPaths = ["/health", "/_framework", "/_content"];

    public static bool IsExportEnabled(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration[EndpointVariable]);

    public static WebApplicationBuilder AddAppTelemetry(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var export = IsExportEnabled(configuration);

        // The Azure SDK creates spans for Blob Storage and Service Bus calls only behind this switch. Service Bus
        // also carries the trace context in each message, so sending and processing an event share one trace.
        AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(
                    serviceName: configuration["OTEL_SERVICE_NAME"] ?? DefaultServiceName,
                    serviceVersion: ServiceVersion())
                .AddAttributes([
                    new("deployment.environment.name", builder.Environment.EnvironmentName.ToLowerInvariant())
                ]))
            .WithTracing(tracing => tracing
                .AddSource(WorkflowMetrics.MeterName)
                .AddSource("Azure.Messaging.ServiceBus.*", "Azure.Storage.Blobs.*")
                .AddAspNetCoreInstrumentation(o =>
                {
                    o.Filter = context => !UntracedPaths.Any(path =>
                        context.Request.Path.StartsWithSegments(path, StringComparison.OrdinalIgnoreCase));
                    o.RecordException = true;
                })
                .AddHttpClientInstrumentation()
                // Each SQL command as a child span. Npgsql records the statement text, but never parameter values.
                .AddNpgsql())
            .WithMetrics(metrics => metrics
                .AddMeter(WorkflowMetrics.MeterName)
                // Built into .NET: HTTP server and client, Kestrel, SignalR (Blazor circuits) and the runtime.
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddMeter("Microsoft.AspNetCore.Server.Kestrel", "Microsoft.AspNetCore.Http.Connections",
                    "Microsoft.AspNetCore.Components", "Microsoft.AspNetCore.Components.Server.Circuits",
                    "System.Runtime", "Npgsql"));

        if (export)
        {
            // Log records keep their TraceId and SpanId, so Grafana can jump from a log line to its trace.
            builder.Logging.AddOpenTelemetry(logging =>
            {
                logging.IncludeFormattedMessage = true;
                logging.IncludeScopes = true;
            });
            // Endpoint, protocol, headers and intervals come from the standard OTEL_* environment variables.
            telemetry.UseOtlpExporter();
        }

        return builder;
    }

    private static string ServiceVersion() =>
        typeof(TelemetrySetup).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";
}
