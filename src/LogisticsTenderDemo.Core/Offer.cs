namespace LogisticsTenderDemo.Core;

public sealed class Offer
{
    public const int CarrierNameMaxLength = 80;
    public const decimal MaxPriceEur = 10_000_000m;
    public const int MaxDeliveryDays = 365;

    private Offer() { }

    public Guid Id { get; private set; }
    public Guid TenderId { get; private set; }
    public string CarrierName { get; private set; } = "";
    public decimal PriceEur { get; private set; }
    public int DeliveryDays { get; private set; }
    public DateTimeOffset SubmittedAtUtc { get; private set; }
    public bool IsWinner { get; private set; }

    // Internal: the only way to create an offer is Tender.SubmitOffer, which checks status and deadline.
    internal static Offer Create(
        Guid id, Guid tenderId, string carrierName, decimal priceEur, int deliveryDays, DateTimeOffset nowUtc)
    {
        if (priceEur is <= 0 or > MaxPriceEur)
            throw new RuleViolationException($"The price must be greater than 0 and at most {MaxPriceEur:0} EUR.");
        if (decimal.Round(priceEur, 2) != priceEur)
            throw new RuleViolationException("The price can have at most two decimal places.");
        if (deliveryDays is <= 0 or > MaxDeliveryDays)
            throw new RuleViolationException($"Delivery time must be between 1 and {MaxDeliveryDays} days.");

        return new Offer
        {
            Id = id,
            TenderId = tenderId,
            CarrierName = Guard.Text(carrierName, "Carrier name", CarrierNameMaxLength),
            PriceEur = priceEur,
            DeliveryDays = deliveryDays,
            SubmittedAtUtc = nowUtc.ToUniversalTime()
        };
    }

    internal void MarkAsWinner() => IsWinner = true;
}
