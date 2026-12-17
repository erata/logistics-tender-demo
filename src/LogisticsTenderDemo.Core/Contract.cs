namespace LogisticsTenderDemo.Core;

public enum ContractStatus { Draft, Approved, SignaturePending, Signed, Failed }

/// <summary>
/// A fictional contract with a SIMULATED signature. It is not a legal document.
/// Draft -> Approved -> SignaturePending -> Signed | Failed, and Failed -> SignaturePending (retry).
/// </summary>
public sealed class Contract
{
    private Contract() { }

    public Guid Id { get; private set; }
    public Guid TenderId { get; private set; }
    public Guid OfferId { get; private set; }
    public ContractStatus Status { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    /// <summary>Identifies the current signature attempt. Callbacks must carry the same value.</summary>
    public string? SignatureRequestId { get; private set; }
    public int SignatureAttempt { get; private set; }

    /// <summary>Optimistic concurrency token, mapped to the PostgreSQL system column xmin.</summary>
    public uint Version { get; private set; }

    /// <summary>Same attempt, same key: a provider can recognize a repeated submission.</summary>
    public string SignatureIdempotencyKey => $"contract-{Id:N}-attempt-{SignatureAttempt}";

    public static Contract CreateDraft(Guid id, Tender tender, Offer offer, DateTimeOffset nowUtc)
    {
        if (tender.Status != TenderStatus.Awarded || offer.TenderId != tender.Id || !offer.IsWinner)
            throw new RuleViolationException("A contract can only be created from the winning offer of an awarded tender.");

        return new Contract
        {
            Id = id,
            TenderId = tender.Id,
            OfferId = offer.Id,
            Status = ContractStatus.Draft,
            CreatedAtUtc = nowUtc.ToUniversalTime()
        };
    }

    public static bool CanMove(ContractStatus from, ContractStatus to) => (from, to) switch
    {
        (ContractStatus.Draft, ContractStatus.Approved) => true,
        (ContractStatus.Approved or ContractStatus.Failed, ContractStatus.SignaturePending) => true,
        (ContractStatus.SignaturePending, ContractStatus.Signed or ContractStatus.Failed) => true,
        _ => false
    };

    public void Approve() => MoveTo(ContractStatus.Approved);

    /// <summary>First attempt (from Approved) or controlled retry (from Failed). Each attempt has its own request ID.</summary>
    public void StartSignature(string requestId)
    {
        MoveTo(ContractStatus.SignaturePending);
        SignatureRequestId = requestId;
        SignatureAttempt++;
    }

    public void ApplySignatureResult(string requestId, SignatureOutcome outcome)
    {
        if (!string.Equals(requestId, SignatureRequestId, StringComparison.Ordinal))
            throw new RuleViolationException("The signature event does not match the current signature request.");
        MoveTo(outcome == SignatureOutcome.Completed ? ContractStatus.Signed : ContractStatus.Failed);
    }

    private void MoveTo(ContractStatus next)
    {
        if (!CanMove(Status, next))
            throw new RuleViolationException($"A contract cannot move from {Status} to {next}.");
        Status = next;
    }
}
