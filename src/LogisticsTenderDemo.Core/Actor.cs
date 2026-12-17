namespace LogisticsTenderDemo.Core;

public static class Roles
{
    public const string Buyer = "Buyer";
    public const string Carrier = "Carrier";
}

/// <summary>
/// The authenticated caller, always built on the server from the signed cookie.
/// It is never bound from a form, query string or JSON body.
/// </summary>
public sealed record Actor(string UserName, string Role, string? CarrierName)
{
    public bool IsBuyer => Role == Roles.Buyer;

    public void RequireBuyer()
    {
        if (!IsBuyer)
            throw new ForbiddenException("Only a buyer can do this.");
    }

    /// <summary>Returns the carrier's own company name, the only name it may submit offers for.</summary>
    public string RequireCarrier() =>
        Role == Roles.Carrier && CarrierName is { Length: > 0 } name
            ? name
            : throw new ForbiddenException("Only a carrier can do this.");
}
