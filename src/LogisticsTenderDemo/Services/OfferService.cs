using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Services;

/// <summary>Has an interface because the component tests replace it with a controllable fake.</summary>
public interface IOfferService
{
    Task<IReadOnlyList<OfferDto>> ListAsync(Actor actor, Guid tenderId, OfferSort sort, CancellationToken ct);
    Task<Guid> SubmitAsync(Actor actor, Guid tenderId, OfferInput input, CancellationToken ct);
    Task AwardAsync(Actor actor, Guid offerId, CancellationToken ct);
}

public sealed class OfferService(
    IDbContextFactory<AppDbContext> dbFactory,
    TimeProvider clock,
    TenderChangeNotifier notifier,
    ILogger<OfferService> logger) : IOfferService
{
    public async Task<IReadOnlyList<OfferDto>> ListAsync(
        Actor actor, Guid tenderId, OfferSort sort, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.TendersVisibleTo(actor).AnyAsync(t => t.Id == tenderId, ct))
            throw new NotFoundException("The tender was not found.");

        var offers = db.OffersVisibleTo(actor).Where(o => o.TenderId == tenderId);
        offers = sort == OfferSort.Price
            ? offers.OrderBy(o => o.PriceEur).ThenBy(o => o.DeliveryDays).ThenBy(o => o.Id)
            : offers.OrderBy(o => o.DeliveryDays).ThenBy(o => o.PriceEur).ThenBy(o => o.Id);
        return await offers
            .Select(o => new OfferDto(
                o.Id, o.TenderId, o.CarrierName, o.PriceEur, o.DeliveryDays, o.SubmittedAtUtc, o.IsWinner))
            .ToListAsync(ct);
    }

    public async Task<Guid> SubmitAsync(Actor actor, Guid tenderId, OfferInput input, CancellationToken ct)
    {
        var carrierName = actor.RequireCarrier();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // FOR SHARE: other offers may be submitted at the same time, but closing or awarding the tender
        // has to wait until this transaction ends. Without it, an offer could slip in after "Closed".
        var tender = (await db.Tenders
                .FromSql($"""SELECT t.*, t.xmin FROM "Tenders" AS t WHERE t."Id" = {tenderId} FOR SHARE""")
                .ToListAsync(ct))
            .SingleOrDefault(t => t.Status != TenderStatus.Draft)
            ?? throw new NotFoundException("The tender was not found.");

        // Read the clock after waiting for the lock, so a late request cannot use an early timestamp.
        var offer = tender.SubmitOffer(
            Guid.CreateVersion7(), carrierName, input.PriceEur ?? 0, input.DeliveryDays ?? 0, clock.GetUtcNow());
        db.Add(offer);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        logger.LogInformation("Offer {OfferId} submitted for tender {TenderId}", offer.Id, tenderId);
        notifier.Publish(tenderId);
        return offer.Id;
    }

    public async Task AwardAsync(Actor actor, Guid offerId, CancellationToken ct)
    {
        actor.RequireBuyer();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var offer = await db.Offers.SingleOrDefaultAsync(o => o.Id == offerId, ct)
            ?? throw new NotFoundException("The offer was not found.");
        var tender = await db.Tenders.SingleAsync(t => t.Id == offer.TenderId, ct);

        var from = tender.Status;
        tender.Award(offer);
        db.Add(new AuditEntry(
            nameof(Tender), tender.Id, from.ToString(), tender.Status.ToString(), actor.UserName, clock.GetUtcNow()));

        // One SaveChanges is one transaction: tender status, winner flag and audit row succeed or fail together.
        // Two buyers at once: for different offers the partial unique index refuses a second winner, and for the
        // same offer the xmin check on the tender finds no row to update. Both end as a ConflictException.
        await db.SaveOrConflictAsync("Another offer was awarded at the same time. Reload to see the winner.", ct);
        logger.LogInformation("Tender {TenderId} awarded to offer {OfferId}", tender.Id, offerId);
        notifier.Publish(tender.Id);
    }
}
