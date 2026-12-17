using System.Diagnostics.Metrics;

namespace LogisticsTenderDemo.Services;

/// <summary>
/// Business counters, readable with dotnet-counters or any OpenTelemetry exporter. They have no tags on
/// purpose: an ID or a carrier name as a tag would create a new time series for every value.
/// </summary>
public sealed class WorkflowMetrics
{
    public const string MeterName = "LogisticsTenderDemo.Workflow";

    public WorkflowMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        OffersSubmitted = meter.CreateCounter<long>("logistics.offers.submitted");
        TendersAwarded = meter.CreateCounter<long>("logistics.tenders.awarded");
        AwardConflicts = meter.CreateCounter<long>("logistics.tenders.award_conflicts");
        SignatureRequestFailures = meter.CreateCounter<long>("logistics.signature.request_failures");
        DuplicateSignatureEvents = meter.CreateCounter<long>("logistics.signature.duplicate_events");
    }

    public Counter<long> OffersSubmitted { get; }
    public Counter<long> TendersAwarded { get; }
    public Counter<long> AwardConflicts { get; }
    public Counter<long> SignatureRequestFailures { get; }
    public Counter<long> DuplicateSignatureEvents { get; }
}
