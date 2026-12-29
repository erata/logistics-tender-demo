using System.Security.Claims;
using LogisticsTenderDemo.Auth;
using Microsoft.AspNetCore.Http.Metadata;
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

        // The archive copy of a signed contract, read from Azure Blob Storage. Same visibility as the contract page.
        app.MapGet("/api/contracts/{id:guid}/archive", async (
                Guid id, ClaimsPrincipal user, IServiceProvider services, CancellationToken ct) =>
            {
                var archive = services.GetService<ContractArchiveService>();
                var document = archive is null ? null : await archive.OpenAsync(user.ToActor(), id, ct);
                return document is null
                    ? Results.NotFound()
                    : Results.Stream(document, "application/json", $"contract-{id:D}.json");
            })
            .WithTags("Contracts").WithName("GetContractArchive").RequireAuthorization()
            // A file result is not recognized as an API result, so say it: 401 instead of a redirect to /login.
            .WithMetadata(new ApiEndpoint())
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private sealed class ApiEndpoint : IDisableCookieRedirectMetadata;
}
