using System.ComponentModel.DataAnnotations;
using LogisticsTenderDemo.Core;

namespace LogisticsTenderDemo.Services;

// Output: immutable DTO records. Entities never leave the service layer.

public sealed record TenderDto(
    Guid Id, string Title, string Origin, string Destination, DateTimeOffset DeadlineUtc, TenderStatus Status, int OfferCount)
{
    public bool AcceptsOffers(DateTimeOffset nowUtc) => Tender.AcceptsOffers(Status, DeadlineUtc, nowUtc);
}

public sealed record OfferDto(
    Guid Id, Guid TenderId, string CarrierName, decimal PriceEur, int DeliveryDays, DateTimeOffset SubmittedAtUtc, bool IsWinner);

public sealed record ContractDto(
    Guid Id, Guid TenderId, string TenderTitle, string CarrierName, decimal PriceEur, int DeliveryDays,
    ContractStatus Status, string? SignatureRequestId, int SignatureAttempt,
    string? ArchiveName = null, DateTimeOffset? ArchivedAtUtc = null);

public sealed record AuditDto(long Id, string? FromStatus, string ToStatus, string Actor, DateTimeOffset AtUtc);

public sealed record DashboardDto(
    int TenderCount, int OfferCount,
    IReadOnlyDictionary<TenderStatus, int> TendersByStatus,
    IReadOnlyDictionary<ContractStatus, int> ContractsByStatus);

public enum OfferSort { Price, DeliveryTime }

/// <summary>Queued: sent to Azure Service Bus, so the outcome is not known yet. See docs/azure.md.</summary>
public enum SignatureEventResult { Applied, Duplicate, Queued }

// Input: mutable classes, because EditForm binds to their properties. The attributes give fast feedback
// in the browser form; the domain checks the same rules again and has the final word.

public sealed class TenderInput
{
    [Required, StringLength(Tender.TitleMaxLength)]
    public string Title { get; set; } = "";

    [Required, StringLength(Tender.PlaceMaxLength)]
    public string Origin { get; set; } = "";

    [Required, StringLength(Tender.PlaceMaxLength)]
    public string Destination { get; set; } = "";

    /// <summary>The user types a UTC value; the form label says so.</summary>
    [Required(ErrorMessage = "The deadline is required.")]
    public DateTime? DeadlineUtc { get; set; }
}

/// <summary>There is no carrier name here on purpose: it comes from the signed-in account.</summary>
public sealed class OfferInput
{
    [Required(ErrorMessage = "The price is required.")]
    [Range(typeof(decimal), "0.01", "10000000", ErrorMessage = "The price must be between 0.01 and 10000000 EUR.")]
    public decimal? PriceEur { get; set; }

    [Required(ErrorMessage = "The delivery time is required.")]
    [Range(1, Offer.MaxDeliveryDays, ErrorMessage = "Delivery time must be between 1 and 365 days.")]
    public int? DeliveryDays { get; set; }
}
