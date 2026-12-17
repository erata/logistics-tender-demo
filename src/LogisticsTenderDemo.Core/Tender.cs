namespace LogisticsTenderDemo.Core;

public enum TenderStatus { Draft, Open, Closed, Awarded }

/// <summary>
/// A request for transport offers. Setters are private, so every state change goes through a
/// method that checks the rules.
/// </summary>
public sealed class Tender
{
    public const int TitleMaxLength = 120;
    public const int PlaceMaxLength = 80;

    private Tender() { } // Used by EF Core when it materializes a row.

    public Guid Id { get; private set; }
    public string Title { get; private set; } = "";
    public string Origin { get; private set; } = "";
    public string Destination { get; private set; } = "";
    public DateTimeOffset DeadlineUtc { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public TenderStatus Status { get; private set; }

    /// <summary>Optimistic concurrency token, mapped to the PostgreSQL system column xmin.</summary>
    public uint Version { get; private set; }

    public static Tender Create(
        Guid id, string title, string origin, string destination, DateTimeOffset deadlineUtc, DateTimeOffset nowUtc)
    {
        if (deadlineUtc <= nowUtc)
            throw new RuleViolationException("The deadline must be in the future.");

        return new Tender
        {
            Id = id,
            Title = Guard.Text(title, "Title", TitleMaxLength),
            Origin = Guard.Text(origin, "Origin", PlaceMaxLength),
            Destination = Guard.Text(destination, "Destination", PlaceMaxLength),
            DeadlineUtc = deadlineUtc.ToUniversalTime(),
            CreatedAtUtc = nowUtc.ToUniversalTime(),
            Status = TenderStatus.Draft
        };
    }

    /// <summary>The only allowed moves. A tender can be awarded early (Open) or after closing (Closed).</summary>
    public static bool CanMove(TenderStatus from, TenderStatus to) => (from, to) switch
    {
        (TenderStatus.Draft, TenderStatus.Open) => true,
        (TenderStatus.Open, TenderStatus.Closed) => true,
        (TenderStatus.Open or TenderStatus.Closed, TenderStatus.Awarded) => true,
        _ => false
    };

    /// <summary>
    /// A passed deadline stops new offers but does not change the status: the buyer still decides when to
    /// close or award. The UI uses the same rule to decide whether it shows the offer form.
    /// </summary>
    public static bool AcceptsOffers(TenderStatus status, DateTimeOffset deadlineUtc, DateTimeOffset nowUtc) =>
        status == TenderStatus.Open && nowUtc < deadlineUtc;

    public void Open(DateTimeOffset nowUtc)
    {
        if (DeadlineUtc <= nowUtc)
            throw new RuleViolationException("A tender with an expired deadline cannot be opened.");
        MoveTo(TenderStatus.Open);
    }

    public void Close() => MoveTo(TenderStatus.Closed);

    public Offer SubmitOffer(Guid offerId, string carrierName, decimal priceEur, int deliveryDays, DateTimeOffset nowUtc)
    {
        if (Status != TenderStatus.Open)
            throw new RuleViolationException($"Offers can only be submitted to an open tender. This tender is {Status}.");
        if (!AcceptsOffers(Status, DeadlineUtc, nowUtc))
            throw new RuleViolationException("The submission deadline has passed.");

        return Offer.Create(offerId, Id, carrierName, priceEur, deliveryDays, nowUtc);
    }

    public void Award(Offer offer)
    {
        if (offer.TenderId != Id)
            throw new RuleViolationException("The offer belongs to a different tender.");
        if (Status == TenderStatus.Awarded)
            throw new ConflictException("This tender has already been awarded. Reload to see the winning offer.");

        MoveTo(TenderStatus.Awarded);
        offer.MarkAsWinner();
    }

    private void MoveTo(TenderStatus next)
    {
        if (!CanMove(Status, next))
            throw new RuleViolationException($"A tender cannot move from {Status} to {next}.");
        Status = next;
    }
}
