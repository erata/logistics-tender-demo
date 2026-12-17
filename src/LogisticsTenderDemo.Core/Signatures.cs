namespace LogisticsTenderDemo.Core;

public enum SignatureOutcome { Completed, Failed }

public sealed record SignatureRequest(string RequestId, string IdempotencyKey, Guid ContractId);

/// <summary>What a provider would send back in a webhook. EventId is unique per event, not per delivery.</summary>
public sealed record SignatureEvent(string EventId, string RequestId, SignatureOutcome Outcome);

/// <summary>
/// The port in the Adapter pattern. The application only knows this interface; an adapter translates
/// it to one specific provider.
/// </summary>
public interface ISignatureProvider
{
    /// <summary>Must be safe to call again with the same idempotency key.</summary>
    Task SubmitAsync(SignatureRequest request, CancellationToken cancellationToken);
}

/// <summary>Record of a processed event. Its primary key is what makes repeated delivery harmless.</summary>
public sealed class ProcessedSignatureEvent
{
    private ProcessedSignatureEvent() { }

    public ProcessedSignatureEvent(SignatureEvent e, Guid contractId, DateTimeOffset nowUtc)
    {
        EventId = e.EventId;
        RequestId = e.RequestId;
        Outcome = e.Outcome;
        ContractId = contractId;
        ProcessedAtUtc = nowUtc.ToUniversalTime();
    }

    public string EventId { get; private set; } = "";
    public string RequestId { get; private set; } = "";
    public SignatureOutcome Outcome { get; private set; }
    public Guid ContractId { get; private set; }
    public DateTimeOffset ProcessedAtUtc { get; private set; }
}
