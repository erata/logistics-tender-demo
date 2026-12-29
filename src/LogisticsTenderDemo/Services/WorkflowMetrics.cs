using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LogisticsTenderDemo.Services;

/// <summary>
/// Business metrics and spans of the tender workflow, readable with dotnet-counters, dotnet-trace or any
/// OpenTelemetry exporter. See docs/observability.md.
/// <para>
/// Metric tags stay low-cardinality on purpose: an ID or a carrier name as a tag would create a new time series
/// for every value. IDs belong on spans, where each trace is stored once.
/// </para>
/// </summary>
public sealed class WorkflowMetrics
{
    /// <summary>Name of both the Meter and the ActivitySource.</summary>
    public const string MeterName = "LogisticsTenderDemo.Workflow";

    /// <summary>Static, like the framework's own sources: spans do not need DI, and a listener can subscribe early.</summary>
    public static readonly ActivitySource ActivitySource = new(MeterName);

    public WorkflowMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        OffersSubmitted = meter.CreateCounter<long>("logistics.offers.submitted", "{offer}",
            "Offers saved by carriers");
        TendersAwarded = meter.CreateCounter<long>("logistics.tenders.awarded", "{tender}",
            "Tenders awarded to a winning offer");
        AwardConflicts = meter.CreateCounter<long>("logistics.tenders.award_conflicts", "{conflict}",
            "Award attempts rejected because another change won the race");
        SignatureRequestFailures = meter.CreateCounter<long>("logistics.signature.request_failures", "{request}",
            "Signature requests that could not be sent to the provider");
        DuplicateSignatureEvents = meter.CreateCounter<long>("logistics.signature.duplicate_events", "{event}",
            "Provider events ignored because they were already processed");
        SignatureEvents = meter.CreateCounter<long>("logistics.signature.events", "{event}",
            "Provider events applied to a contract, tagged with signature.outcome");
        SignatureRequestDuration = meter.CreateHistogram<double>("logistics.signature.request.duration", "s",
            "Duration of the call to the signature provider, tagged with signature.result",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10] });
        ContractsArchived = meter.CreateCounter<long>("logistics.contracts.archived", "{contract}",
            "Signed contracts copied to the archive");
        ArchiveFailures = meter.CreateCounter<long>("logistics.contracts.archive_failures", "{attempt}",
            "Archive attempts that failed and will be repeated");
        SignatureQueueMessages = meter.CreateCounter<long>("logistics.signature.queue.messages", "{message}",
            "Signature events received from Azure Service Bus, tagged with message.result");
    }

    public Counter<long> OffersSubmitted { get; }
    public Counter<long> TendersAwarded { get; }
    public Counter<long> AwardConflicts { get; }
    public Counter<long> SignatureRequestFailures { get; }
    public Counter<long> DuplicateSignatureEvents { get; }
    public Counter<long> SignatureEvents { get; }
    public Histogram<double> SignatureRequestDuration { get; }
    public Counter<long> ContractsArchived { get; }
    public Counter<long> ArchiveFailures { get; }
    public Counter<long> SignatureQueueMessages { get; }

    /// <summary>
    /// Records a zero for every series, so each one exists before its first real event. Prometheus computes
    /// increase() from the difference between samples: a series that first appears with the value 1 would show
    /// no increase at all for that first event.
    /// </summary>
    public void PublishInitialValues()
    {
        OffersSubmitted.Add(0);
        TendersAwarded.Add(0);
        AwardConflicts.Add(0);
        SignatureRequestFailures.Add(0);
        DuplicateSignatureEvents.Add(0);
        foreach (var outcome in Enum.GetNames<Core.SignatureOutcome>())
            SignatureEvents.Add(0, new KeyValuePair<string, object?>("signature.outcome", outcome));
        ContractsArchived.Add(0);
        ArchiveFailures.Add(0);
        string[] queueResults = ["applied", "duplicate", "retried", "dead_lettered"];
        foreach (var result in queueResults)
            SignatureQueueMessages.Add(0, new KeyValuePair<string, object?>("message.result", result));
    }

    /// <summary>Starts a span for one workflow step. Returns null when nobody listens, so callers use "?.".</summary>
    public static Activity? StartActivity(string name) => ActivitySource.StartActivity(name);
}

/// <summary>
/// Calls <see cref="WorkflowMetrics.PublishInitialValues"/> once at startup. Registered after OpenTelemetry, whose
/// hosted service starts first and creates the MeterProvider: earlier measurements would have no listener.
/// </summary>
public sealed class WorkflowMetricsInitializer(WorkflowMetrics metrics) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        metrics.PublishInitialValues();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
