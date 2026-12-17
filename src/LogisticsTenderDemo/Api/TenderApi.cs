using System.Security.Claims;
using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Services;

namespace LogisticsTenderDemo.Api;

/// <summary>
/// A small read-only API that shows Minimal API route groups. The Blazor pages do not call it: they run on
/// the server and use the same services directly, so the access rules are identical.
/// </summary>
public static class TenderApi
{
    public static void MapTenderApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/tenders").WithTags("Tenders").RequireAuthorization()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/", async (ClaimsPrincipal user, TenderService tenders, CancellationToken ct) =>
                TypedResults.Ok(await tenders.ListAsync(user.ToActor(), ct)))
            .WithName("ListTenders");

        group.MapGet("/{id:guid}/offers", async (
                Guid id, ClaimsPrincipal user, IOfferService offers, CancellationToken ct, OfferSort sort = OfferSort.Price) =>
                TypedResults.Ok(await offers.ListAsync(user.ToActor(), id, sort, ct)))
            .WithName("ListOffers")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}
