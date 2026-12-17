using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Services;

public sealed class ContractService(
    IDbContextFactory<AppDbContext> dbFactory,
    ISignatureProvider signatureProvider,
    TimeProvider clock,
    ILogger<ContractService> logger)
{
    private const string Conflict = "This contract was changed by someone else. Reload and try again.";
    private const string ProviderActor = "signature-simulator";

    public async Task<ContractDto> GetAsync(Actor actor, Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query =
            from c in db.ContractsVisibleTo(actor)
            join t in db.Tenders on c.TenderId equals t.Id
            join o in db.Offers on c.OfferId equals o.Id
            where c.Id == id
            select new ContractDto(c.Id, c.TenderId, t.Title, o.CarrierName, o.PriceEur, o.DeliveryDays,
                c.Status, c.SignatureRequestId, c.SignatureAttempt);
        return await query.SingleOrDefaultAsync(ct) ?? throw new NotFoundException("The contract was not found.");
    }

    public async Task<Guid?> FindByTenderAsync(Actor actor, Guid tenderId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ContractsVisibleTo(actor)
            .Where(c => c.TenderId == tenderId).Select(c => (Guid?)c.Id).SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<AuditDto>> GetHistoryAsync(Actor actor, Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.ContractsVisibleTo(actor).AnyAsync(c => c.Id == id, ct))
            throw new NotFoundException("The contract was not found.");
        return await db.AuditEntries.AsNoTracking()
            .Where(a => a.EntityType == nameof(Contract) && a.EntityId == id)
            .OrderBy(a => a.Id)
            .Select(a => new AuditDto(a.Id, a.FromStatus, a.ToStatus, a.Actor, a.AtUtc))
            .ToListAsync(ct);
    }

    public async Task<Guid> CreateDraftAsync(Actor actor, Guid tenderId, CancellationToken ct)
    {
        actor.RequireBuyer();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tender = await db.Tenders.SingleOrDefaultAsync(t => t.Id == tenderId, ct)
            ?? throw new NotFoundException("The tender was not found.");
        var winner = await db.Offers.SingleOrDefaultAsync(o => o.TenderId == tenderId && o.IsWinner, ct)
            ?? throw new RuleViolationException("Select a winning offer first.");

        var now = clock.GetUtcNow();
        var contract = Contract.CreateDraft(Guid.CreateVersion7(), tender, winner, now);
        db.Add(contract);
        db.Add(new AuditEntry(nameof(Contract), contract.Id, null, contract.Status.ToString(), actor.UserName, now));
        await db.SaveOrConflictAsync("A contract already exists for this tender. Reload to see it.", ct);
        logger.LogInformation("Contract {ContractId} created for tender {TenderId}", contract.Id, tenderId);
        return contract.Id;
    }

    public async Task ApproveAsync(Actor actor, Guid id, CancellationToken ct)
    {
        actor.RequireBuyer();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await ChangeAsync(db, await FindAsync(db, id, ct), c => c.Approve(), actor.UserName, ct);
    }

    /// <summary>
    /// Starts the first attempt or a retry after a failure. The request ID is committed BEFORE the provider
    /// is called, and no transaction is open during the call. If the call fails, the contract stays
    /// SignaturePending and <see cref="ResubmitSignatureAsync"/> can repeat the same request safely.
    /// </summary>
    public async Task StartSignatureAsync(Actor actor, Guid id, CancellationToken ct)
    {
        actor.RequireBuyer();
        SignatureRequest request;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var contract = await FindAsync(db, id, ct);
            await ChangeAsync(db, contract, c => c.StartSignature($"req-{Guid.CreateVersion7():N}"), actor.UserName, ct);
            request = ToRequest(contract);
        }

        await signatureProvider.SubmitAsync(request, ct);
    }

    /// <summary>Closes the gap "saved, but the provider call failed": same request ID, same idempotency key.</summary>
    public async Task ResubmitSignatureAsync(Actor actor, Guid id, CancellationToken ct)
    {
        actor.RequireBuyer();
        SignatureRequest request;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var contract = await FindAsync(db, id, ct);
            if (contract.Status != ContractStatus.SignaturePending)
                throw new RuleViolationException("Only a pending signature request can be sent again.");
            request = ToRequest(contract);
        }

        await signatureProvider.SubmitAsync(request, ct);
    }

    /// <summary>
    /// Handles what a real provider would deliver by webhook, possibly more than once and concurrently.
    /// </summary>
    public async Task<SignatureEventResult> HandleSignatureEventAsync(SignatureEvent e, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // FOR UPDATE serializes deliveries for one contract. A second delivery waits here, and then its
        // duplicate check below sees the row that the first one committed.
        var contract = (await db.Contracts
                .FromSql($"""SELECT c.*, c.xmin FROM "Contracts" AS c WHERE c."SignatureRequestId" = {e.RequestId} FOR UPDATE""")
                .ToListAsync(ct))
            .SingleOrDefault();

        var known = await db.ProcessedSignatureEvents.AsNoTracking()
            .SingleOrDefaultAsync(p => p.EventId == e.EventId, ct);
        if (known is not null)
        {
            if (known.RequestId != e.RequestId || known.Outcome != e.Outcome)
                throw new ConflictException("This event ID was already used with different content.");
            logger.LogInformation("Signature event {EventId} ignored as a duplicate", e.EventId);
            return SignatureEventResult.Duplicate;
        }

        if (contract is null)
            throw new RuleViolationException("The signature event does not match a current signature request.");

        // Event record and state change commit together. Either both exist or neither does.
        db.Add(new ProcessedSignatureEvent(e, contract.Id, clock.GetUtcNow()));
        await ChangeAsync(db, contract, c => c.ApplySignatureResult(e.RequestId, e.Outcome), ProviderActor, ct);
        await transaction.CommitAsync(ct);
        return SignatureEventResult.Applied;
    }

    /// <summary>Demo button: plays the provider's role and delivers one event for the current request.</summary>
    public async Task<SignatureEventResult> SimulateResultAsync(
        Actor actor, Guid id, SignatureOutcome outcome, CancellationToken ct)
    {
        actor.RequireBuyer();
        var contract = await GetAsync(actor, id, ct);
        if (contract.SignatureRequestId is not { } requestId)
            throw new RuleViolationException("Start the simulated signature first.");
        return await HandleSignatureEventAsync(new SignatureEvent($"evt-{Guid.CreateVersion7():N}", requestId, outcome), ct);
    }

    /// <summary>Demo button: delivers the last processed event again to show that nothing changes.</summary>
    public async Task<SignatureEventResult> ReplayLastEventAsync(Actor actor, Guid id, CancellationToken ct)
    {
        actor.RequireBuyer();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var last = await db.ProcessedSignatureEvents.AsNoTracking()
            .Where(p => p.ContractId == id).OrderByDescending(p => p.ProcessedAtUtc)
            .Select(p => new SignatureEvent(p.EventId, p.RequestId, p.Outcome))
            .FirstOrDefaultAsync(ct)
            ?? throw new RuleViolationException("There is no signature event to repeat yet.");
        return await HandleSignatureEventAsync(last, ct);
    }

    private static SignatureRequest ToRequest(Contract c) => new(c.SignatureRequestId!, c.SignatureIdempotencyKey, c.Id);

    private static async Task<Contract> FindAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        await db.Contracts.SingleOrDefaultAsync(c => c.Id == id, ct)
        ?? throw new NotFoundException("The contract was not found.");

    private async Task ChangeAsync(
        AppDbContext db, Contract contract, Action<Contract> change, string actor, CancellationToken ct)
    {
        var from = contract.Status;
        change(contract);
        db.Add(new AuditEntry(
            nameof(Contract), contract.Id, from.ToString(), contract.Status.ToString(), actor, clock.GetUtcNow()));
        await db.SaveOrConflictAsync(Conflict, ct);
        logger.LogInformation("Contract {ContractId} moved from {From} to {To}", contract.Id, from, contract.Status);
    }
}
