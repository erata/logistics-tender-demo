using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using static LogisticsTenderDemo.IntegrationTests.PostgresApp;

namespace LogisticsTenderDemo.IntegrationTests;

[Collection(PostgresCollection.Name)]
public partial class AccessTests(PostgresApp app)
{
    private HttpClient NewClient() => app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private async Task<HttpClient> SignInAsync(Actor actor)
    {
        var client = NewClient();
        using var response = await PostLoginAsync(client, actor.UserName, Password);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private static async Task<HttpResponseMessage> PostLoginAsync(
        HttpClient client, string user, string password, string url = "/login")
    {
        var token = Token().Match(await client.GetStringAsync("/login")).Groups[1].Value;
        return await client.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = token,
            ["Input.UserName"] = user,
            ["Input.Password"] = password
        }));
    }

    [Fact]
    public async Task Health_endpoints_are_public()
    {
        using var client = NewClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Anonymous_api_call_gets_401_and_anonymous_page_goes_to_login()
    {
        using var client = NewClient();
        var api = await client.GetAsync("/api/tenders");
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        Assert.Equal("application/problem+json", api.Content.Headers.ContentType?.MediaType);
        Assert.True(api.Headers.Contains("X-Correlation-ID"));

        var page = await client.GetAsync("/tenders");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Contains("/login", page.Headers.Location!.ToString());
    }

    [Fact]
    public async Task OpenApi_is_not_served_outside_development()
    {
        using var client = NewClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json")).StatusCode);
    }

    [Fact]
    public async Task Wrong_password_and_missing_antiforgery_token_do_not_sign_in()
    {
        using var client = NewClient();
        using var wrong = await PostLoginAsync(client, Buyer.UserName, "wrong");
        Assert.Contains("account or password is wrong", await wrong.Content.ReadAsStringAsync());

        using var noToken = await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["Input.UserName"] = Buyer.UserName,
            ["Input.Password"] = Password
        }));
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/tenders")).StatusCode);
    }

    [Theory]
    [InlineData("//example.org")]
    [InlineData("/\\example.org")]
    [InlineData("/\t/example.org")] // Browsers remove the tab.
    [InlineData("https://example.org")]
    public async Task Login_does_not_redirect_to_other_sites(string returnUrl)
    {
        using var client = NewClient();
        using var response = await PostLoginAsync(
            client, Buyer.UserName, Password, $"/login?ReturnUrl={Uri.EscapeDataString(returnUrl)}");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.DoesNotContain("example.org", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Login_returns_to_the_requested_local_page()
    {
        using var client = NewClient();
        using var response = await PostLoginAsync(client, Buyer.UserName, Password, "/login?ReturnUrl=%2Ftenders");
        Assert.EndsWith("/tenders", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Carrier_sees_only_its_own_offers_in_the_api()
    {
        var tenderId = await app.OpenTenderAsync();
        var own = await app.SubmitAsync(Alpha, tenderId, 100m, 2);
        await app.SubmitAsync(Beta, tenderId, 90m, 3);

        using var carrier = await SignInAsync(Alpha);
        using var buyer = await SignInAsync(Buyer);
        var carrierView = await carrier.GetFromJsonAsync<JsonElement>($"/api/tenders/{tenderId}/offers");
        var buyerView = await buyer.GetFromJsonAsync<JsonElement>($"/api/tenders/{tenderId}/offers");

        Assert.Equal(own, Assert.Single(carrierView.EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(2, buyerView.GetArrayLength());
    }

    [Fact]
    public async Task Draft_tender_is_hidden_from_carriers()
    {
        var id = await app.Async<TenderService, Guid>(s => s.CreateAsync(Buyer, new TenderInput
        {
            Title = "Hidden",
            Origin = "A",
            Destination = "B",
            DeadlineUtc = DateTime.UtcNow.AddDays(1)
        }, default));

        using var carrier = await SignInAsync(Alpha);
        var response = await carrier.GetAsync($"/api/tenders/{id}/offers");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        await Assert.ThrowsAsync<NotFoundException>(() => app.SubmitAsync(Alpha, id, 100m, 2));
    }

    [Fact]
    public async Task Services_enforce_roles_and_ownership()
    {
        var tenderId = await app.OpenTenderAsync();
        var offerId = await app.SubmitAsync(Alpha, tenderId, 100m, 2);
        await Assert.ThrowsAsync<ForbiddenException>(() => app.SubmitAsync(Buyer, tenderId, 100m, 2));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            app.Async<IOfferService>(s => s.AwardAsync(Alpha, offerId, default)));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            app.Async<TenderService>(s => s.CloseAsync(Alpha, tenderId, default)));

        var contractId = await app.PendingContractAsync(); // Won by Alpha.
        await app.Async<ContractService, ContractDto>(s => s.GetAsync(Alpha, contractId, default));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            app.Async<ContractService, ContractDto>(s => s.GetAsync(Beta, contractId, default)));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            app.Async<ContractService>(s => s.ApproveAsync(Alpha, contractId, default)));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/tenders")]
    public async Task Pages_are_rendered_for_a_signed_in_user(string url)
    {
        await app.OpenTenderAsync();
        using var client = await SignInAsync(Buyer);
        Assert.Contains(url == "/" ? "Tenders by status" : "Integration test", await client.GetStringAsync(url));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex Token();
}
