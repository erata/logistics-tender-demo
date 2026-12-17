using LogisticsTenderDemo.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LogisticsTenderDemo.Data;

public static class DbContextExtensions
{
    /// <summary>
    /// Saves everything in one transaction and turns "someone was faster" into a
    /// <see cref="ConflictException"/> instead of overwriting their change.
    /// </summary>
    public static async Task SaveOrConflictAsync(this AppDbContext db, string conflictMessage, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException) // UPDATE ... WHERE xmin = @old matched no row.
        {
            throw new ConflictException(conflictMessage);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new ConflictException(conflictMessage);
        }
    }

    // One place decides what a caller may see. Pages and API endpoints both use these filters.

    public static IQueryable<Tender> TendersVisibleTo(this AppDbContext db, Actor actor) =>
        actor.IsBuyer
            ? db.Tenders.AsNoTracking()
            : db.Tenders.AsNoTracking().Where(t => t.Status != TenderStatus.Draft);

    public static IQueryable<Offer> OffersVisibleTo(this AppDbContext db, Actor actor)
    {
        if (actor.IsBuyer)
            return db.Offers.AsNoTracking();
        var carrierName = actor.RequireCarrier();
        return db.Offers.AsNoTracking().Where(o => o.CarrierName == carrierName);
    }

    public static IQueryable<Contract> ContractsVisibleTo(this AppDbContext db, Actor actor)
    {
        var offers = db.OffersVisibleTo(actor);
        return db.Contracts.AsNoTracking().Where(c => offers.Any(o => o.Id == c.OfferId));
    }
}
