namespace LogisticsTenderDemo.Core;

public enum ContractStatus { Draft, Approved, SignaturePending, Signed, Failed }

/// <summary>
/// A fictional contract with a SIMULATED signature. It is not a legal document.
/// Draft -> Approved -> SignaturePending -> Signed | Failed, and Failed -> SignaturePending (retry).
/// </summary>
public sealed class Contract
{
    public const int ArchiveNameMaxLength = 200;

    private Contract() { }

    public Guid Id { get; private set; }
    public Guid TenderId { get; private set; }
    public Guid OfferId { get; private set; }
    public ContractStatus Status { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    /// <summary>Identifies the current signature attempt. Callbacks must carry the same value.</summary>
    public string? SignatureRequestId { get; private set; }
    public int SignatureAttempt { get; private set; }

    /// <summary>Where the archive copy of the signed contract is stored, for example a blob name. Null until archived.</summary>
    public string? ArchiveName { get; private set; }
    public DateTimeOffset? ArchivedAtUtc { get; private set; }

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

    /// <summary>
    /// Records that the signed contract was copied to the archive. The archive is written first and this is
    /// saved afterwards, so a crash in between only repeats the upload, which the archive accepts.
    /// </summary>
    public void RecordArchive(string archiveName, DateTimeOffset nowUtc)
    {
        if (Status != ContractStatus.Signed)
            throw new RuleViolationException("Only a signed contract can be archived.");
        if (ArchiveName is not null)
            throw new RuleViolationException("The contract is already archived.");
        ArchiveName = Guard.Text(archiveName, "Archive name", ArchiveNameMaxLength);
        ArchivedAtUtc = nowUtc.ToUniversalTime();
    }

    private void MoveTo(ContractStatus next)
    {
        if (!CanMove(Status, next))
            throw new RuleViolationException($"A contract cannot move from {Status} to {next}.");
        Status = next;
    }
}
