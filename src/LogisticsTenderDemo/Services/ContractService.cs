using System.Diagnostics;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Integrations;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Services;

public sealed class ContractService(
    IDbContextFactory<AppDbContext> dbFactory,
    ISignatureProvider signatureProvider,
    TimeProvider clock,
    TenderChangeNotifier notifier,
    WorkflowMetrics metrics,
    ILogger<ContractService> logger,
    SignatureEventQueue? queue = null)
{
    private const string Conflict = "This contract was changed by someone else. Check its current status before you try again.";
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
                c.Status, c.SignatureRequestId, c.SignatureAttempt, c.ArchiveName, c.ArchivedAtUtc);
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
        await db.SaveOrConflictAsync("A contract already exists for this tender.",
            ct, AppDbContext.OneContractPerTender, AppDbContext.OneContractPerOffer);
        logger.LogInformation("Contract {ContractId} created for tender {TenderId}", contract.Id, tenderId);
        notifier.Publish(tenderId);
        return contract.Id;
    }

    public async Task ApproveAsync(Actor actor, Guid id, CancellationToken ct)
    {
        actor.RequireBuyer();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var contract = await FindAsync(db, id, ct);
        var from = await SaveTransitionAsync(db, contract, c => c.Approve(), actor.UserName, ct);
        AnnounceTransition(contract, from);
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
            var from = await SaveTransitionAsync(
                db, contract, c => c.StartSignature($"req-{Guid.CreateVersion7():N}"), actor.UserName, ct);
            AnnounceTransition(contract, from);
            request = ToRequest(contract);
        }

        await SendAsync(request, ct);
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

        await SendAsync(request, ct);
    }

    /// <summary>
    /// Handles what a real provider would deliver by webhook, possibly more than once and concurrently.
    /// </summary>
    public async Task<SignatureEventResult> HandleSignatureEventAsync(SignatureEvent e, CancellationToken ct)
    {
        using var activity = WorkflowMetrics.StartActivity("signature.event");
        activity?.SetTag("signature.request_id", e.RequestId);
        activity?.SetTag("signature.event_id", e.EventId);
        activity?.SetTag("signature.outcome", e.Outcome.ToString());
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
            metrics.DuplicateSignatureEvents.Add(1);
            activity?.SetTag("signature.duplicate", true);
            return SignatureEventResult.Duplicate;
        }

        if (contract is null)
            throw new RuleViolationException("The signature event does not match a current signature request.");

        // Event record and state change commit together. Either both exist or neither does.
        db.Add(new ProcessedSignatureEvent(e, contract.Id, clock.GetUtcNow()));
        var from = await SaveTransitionAsync(
            db, contract, c => c.ApplySignatureResult(e.RequestId, e.Outcome), ProviderActor, ct);
        await transaction.CommitAsync(ct);
        activity?.SetTag("contract.id", contract.Id);
        metrics.SignatureEvents.Add(1, new KeyValuePair<string, object?>("signature.outcome", e.Outcome.ToString()));
        AnnounceTransition(contract, from);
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
        return await DeliverAsync(new SignatureEvent($"evt-{Guid.CreateVersion7():N}", requestId, outcome), ct);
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
        return await DeliverAsync(last, ct);
    }

    /// <summary>
    /// The way a provider event reaches <see cref="HandleSignatureEventAsync"/>: through the Azure Service Bus queue
    /// when one is configured, otherwise directly. The queue's consumer calls the same method.
    /// </summary>
    private async Task<SignatureEventResult> DeliverAsync(SignatureEvent e, CancellationToken ct)
    {
        if (queue is null)
            return await HandleSignatureEventAsync(e, ct);
        await queue.SendAsync(e, ct);
        logger.LogInformation("Signature event {EventId} sent to Service Bus", e.EventId);
        return SignatureEventResult.Queued;
    }

    private static SignatureRequest ToRequest(Contract c) => new(c.SignatureRequestId!, c.SignatureIdempotencyKey, c.Id);

    private static async Task<Contract> FindAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        await db.Contracts.SingleOrDefaultAsync(c => c.Id == id, ct)
        ?? throw new NotFoundException("The contract was not found.");

    private async Task SendAsync(SignatureRequest request, CancellationToken ct)
    {
        // A span of its own, so a trace shows how long the provider took apart from the database work.
        using var activity = WorkflowMetrics.StartActivity("signature.send");
        activity?.SetTag("contract.id", request.ContractId);
        activity?.SetTag("signature.request_id", request.RequestId);
        var started = clock.GetTimestamp();
        try
        {
            await signatureProvider.SubmitAsync(request, ct);
            RecordDuration("sent");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            RecordDuration("failed");
            activity?.AddException(ex);
            activity?.SetStatus(ActivityStatusCode.Error, "Signature provider unavailable");
            logger.LogError(ex, "Signature request {RequestId} for contract {ContractId} could not be sent",
                request.RequestId, request.ContractId);
            metrics.SignatureRequestFailures.Add(1);
            throw new ProviderUnavailableException(
                "The signature request is saved, but it could not be sent to the provider. Use \"Send request again\".", ex);
        }

        void RecordDuration(string result) => metrics.SignatureRequestDuration.Record(
            clock.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("signature.result", result));
    }

    /// <summary>
    /// Saves one transition with its audit entry and returns the previous status. The caller may have an open
    /// transaction, so this method must not announce success: see <see cref="AnnounceTransition"/>.
    /// </summary>
    private async Task<ContractStatus> SaveTransitionAsync(
        AppDbContext db, Contract contract, Action<Contract> change, string actor, CancellationToken ct)
    {
        var from = contract.Status;
        change(contract);
        db.Add(new AuditEntry(
            nameof(Contract), contract.Id, from.ToString(), contract.Status.ToString(), actor, clock.GetUtcNow()));
        await db.SaveOrConflictAsync(Conflict, ct, AppDbContext.OneRecordPerSignatureEvent);
        return from;
    }

    /// <summary>Call this only after the commit.</summary>
    private void AnnounceTransition(Contract contract, ContractStatus from)
    {
        logger.LogInformation("Contract {ContractId} moved from {From} to {To}", contract.Id, from, contract.Status);
        notifier.Publish(contract.TenderId);
    }
}
