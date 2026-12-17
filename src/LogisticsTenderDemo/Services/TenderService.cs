using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Services;

public sealed class TenderService(
    IDbContextFactory<AppDbContext> dbFactory,
    TimeProvider clock,
    TenderChangeNotifier notifier,
    ILogger<TenderService> logger)
{
    public async Task<IReadOnlyList<TenderDto>> ListAsync(Actor actor, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.TendersVisibleTo(actor).OrderBy(t => t.DeadlineUtc).ThenBy(t => t.Id);
        return await Project(query, db, actor).ToListAsync(ct);
    }

    public async Task<TenderDto> GetAsync(Actor actor, Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await Project(db.TendersVisibleTo(actor).Where(t => t.Id == id), db, actor).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("The tender was not found.");
    }

    public async Task<DashboardDto> GetDashboardAsync(Actor actor, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tenders = await db.TendersVisibleTo(actor)
            .GroupBy(t => t.Status).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var contracts = await db.ContractsVisibleTo(actor)
            .GroupBy(c => c.Status).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var offerCount = await db.OffersVisibleTo(actor).CountAsync(ct);
        return new DashboardDto(tenders.Values.Sum(), offerCount, tenders, contracts);
    }

    public async Task<Guid> CreateAsync(Actor actor, TenderInput input, CancellationToken ct)
    {
        actor.RequireBuyer();
        if (input.DeadlineUtc is not { } deadline)
            throw new RuleViolationException("The deadline is required.");

        var now = clock.GetUtcNow();
        var deadlineUtc = new DateTimeOffset(DateTime.SpecifyKind(deadline, DateTimeKind.Utc));
        var tender = Tender.Create(Guid.CreateVersion7(), input.Title, input.Origin, input.Destination, deadlineUtc, now);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.Add(tender);
        db.Add(new AuditEntry(nameof(Tender), tender.Id, null, tender.Status.ToString(), actor.UserName, now));
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Tender {TenderId} created", tender.Id);
        return tender.Id;
    }

    public Task OpenAsync(Actor actor, Guid id, CancellationToken ct) =>
        ChangeStatusAsync(actor, id, t => t.Open(clock.GetUtcNow()), ct);

    public Task CloseAsync(Actor actor, Guid id, CancellationToken ct) =>
        ChangeStatusAsync(actor, id, t => t.Close(), ct);

    private async Task ChangeStatusAsync(Actor actor, Guid id, Action<Tender> change, CancellationToken ct)
    {
        actor.RequireBuyer();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tender = await db.Tenders.SingleOrDefaultAsync(t => t.Id == id, ct)
            ?? throw new NotFoundException("The tender was not found.");

        var from = tender.Status;
        change(tender);
        db.Add(new AuditEntry(
            nameof(Tender), id, from.ToString(), tender.Status.ToString(), actor.UserName, clock.GetUtcNow()));
        await db.SaveOrConflictAsync("This tender was changed by someone else. Check its current status before you try again.", ct);
        logger.LogInformation("Tender {TenderId} moved from {From} to {To}", id, from, tender.Status);
        notifier.Publish(id);
    }

    // The projection becomes SQL: only these columns are read, and the count is a subquery, not N+1 queries.
    private static IQueryable<TenderDto> Project(IQueryable<Tender> tenders, AppDbContext db, Actor actor)
    {
        var offers = db.OffersVisibleTo(actor);
        return tenders.Select(t => new TenderDto(
            t.Id, t.Title, t.Origin, t.Destination, t.DeadlineUtc, t.Status, offers.Count(o => o.TenderId == t.Id)));
    }
}
