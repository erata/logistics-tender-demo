namespace LogisticsTenderDemo.Core;

/// <summary>
/// Append-only history of state changes. It holds identifiers and status names only:
/// no prices, no contract text, no credentials.
/// </summary>
public sealed class AuditEntry
{
    private AuditEntry() { }

    public AuditEntry(
        string entityType, Guid entityId, string? fromStatus, string toStatus, string actor, DateTimeOffset nowUtc)
    {
        EntityType = entityType;
        EntityId = entityId;
        FromStatus = fromStatus;
        ToStatus = toStatus;
        Actor = actor;
        AtUtc = nowUtc.ToUniversalTime();
    }

    public long Id { get; private set; }
    public string EntityType { get; private set; } = "";
    public Guid EntityId { get; private set; }
    public string? FromStatus { get; private set; }
    public string ToStatus { get; private set; } = "";
    public string Actor { get; private set; } = "";
    public DateTimeOffset AtUtc { get; private set; }
}
