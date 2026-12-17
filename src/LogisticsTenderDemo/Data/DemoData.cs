using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Core;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Data;

/// <summary>Opt-in fictional data with fixed IDs and dates, so every environment shows the same thing.</summary>
public static class DemoData
{
    public static readonly Guid OpenTenderId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static readonly Guid DraftTenderId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static readonly DateTimeOffset CreatedAt = new(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Deadline = new(2035, 6, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Safe to run again: existing rows are never changed.</summary>
    public static async Task SeedAsync(AppDbContext db, CancellationToken ct)
    {
        if (!await db.Tenders.AnyAsync(t => t.Id == OpenTenderId, ct))
        {
            var open = Tender.Create(OpenTenderId, "Machine parts, 12 pallets", "Hamburg", "Vienna", Deadline, CreatedAt);
            open.Open(CreatedAt);
            db.Add(open);
            db.Add(open.SubmitOffer(Guid.Parse("11111111-1111-4111-8111-00000000000a"),
                DemoAccounts.AlphaCarrier, 1840.00m, 4, CreatedAt.AddHours(2)));
            db.Add(open.SubmitOffer(Guid.Parse("11111111-1111-4111-8111-00000000000b"),
                DemoAccounts.BetaCarrier, 2190.50m, 2, CreatedAt.AddHours(3)));
        }

        if (!await db.Tenders.AnyAsync(t => t.Id == DraftTenderId, ct))
            db.Add(Tender.Create(DraftTenderId, "Refrigerated food, weekly run", "Lyon", "Milan", Deadline, CreatedAt));

        await db.SaveChangesAsync(ct);
    }
}
