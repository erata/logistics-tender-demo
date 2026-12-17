using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Services;
using Microsoft.Extensions.Options;

namespace LogisticsTenderDemo.Operations;

/// <summary>
/// The same end-to-end check for native, Compose and Kubernetes. HTTP covers health, login, pages and
/// the API of the running app. The workflow runs through the application services against the same
/// database. It does NOT click in a browser; see docs/verification.md for that part.
/// Usage: smoke [--url http://localhost:8080] [--verify-contract ID]
/// </summary>
public static partial class SmokeCheck
{
    public static async Task RunAsync(string[] args, IServiceProvider services, CancellationToken ct)
    {
        if (!services.GetRequiredService<IConfiguration>().GetValue<bool>("Demo:SmokeEnabled"))
            throw new InvalidOperationException("The smoke check writes demo data. Set Demo__SmokeEnabled=true to allow it.");

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(Option(args, "--url") ?? "http://localhost:8080"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        var password = services.GetRequiredService<IOptions<DemoAuthOptions>>().Value.Password;
        var (buyer, carrier) = (DemoAccounts.All[0], DemoAccounts.All[1]);
        var contracts = services.GetRequiredService<ContractService>();

        await ExpectStatusAsync(http, "/health/live", HttpStatusCode.OK, ct);
        await ExpectStatusAsync(http, "/health/ready", HttpStatusCode.OK, ct);
        await ExpectStatusAsync(http, "/api/tenders", HttpStatusCode.Unauthorized, ct);
        await SignInAsync(http, buyer.UserName, password, ct);
        var dashboard = await http.GetStringAsync("/", ct);
        Check(dashboard.Contains("Tenders by status") || dashboard.Contains("No tenders yet"), "dashboard is rendered for the buyer");

        if (Option(args, "--verify-contract") is { } id)
        {
            var kept = await contracts.GetAsync(buyer, Guid.Parse(id), ct);
            Check(kept.Status == ContractStatus.Signed, $"contract {id} is still Signed");
            var page = await http.GetStringAsync($"/contracts/{id}", ct);
            Check(page.Contains("Signed"), "contract page shows the persisted status");
            Console.WriteLine("SMOKE PASSED (persisted data)");
            return;
        }

        var tenders = services.GetRequiredService<TenderService>();
        var offers = services.GetRequiredService<IOfferService>();

        var tenderId = await tenders.CreateAsync(buyer, new TenderInput
        {
            Title = "Smoke check tender",
            Origin = "Porto",
            Destination = "Ghent",
            DeadlineUtc = DateTime.UtcNow.AddDays(7)
        }, ct);
        await tenders.OpenAsync(buyer, tenderId, ct);
        Check(true, "tender created and opened");

        await ExpectRejectedAsync<RuleViolationException>("offer with a negative price is rejected", () =>
            offers.SubmitAsync(carrier, tenderId, new OfferInput { PriceEur = -1, DeliveryDays = 3 }, ct));
        var offerId = await offers.SubmitAsync(carrier, tenderId, new OfferInput { PriceEur = 950.50m, DeliveryDays = 3 }, ct);
        using (var json = JsonDocument.Parse(await http.GetStringAsync($"/api/tenders/{tenderId}/offers", ct)))
            Check(json.RootElement.GetArrayLength() == 1, "API of the running app returns the new offer");

        await ExpectRejectedAsync<ForbiddenException>("carrier cannot award", () => offers.AwardAsync(carrier, offerId, ct));
        await offers.AwardAsync(buyer, offerId, ct);
        await ExpectRejectedAsync<ConflictException>("second award is a conflict", () => offers.AwardAsync(buyer, offerId, ct));

        var contractId = await contracts.CreateDraftAsync(buyer, tenderId, ct);
        await contracts.ApproveAsync(buyer, contractId, ct);
        await contracts.StartSignatureAsync(buyer, contractId, ct);
        await contracts.SimulateResultAsync(buyer, contractId, SignatureOutcome.Failed, ct);
        Check((await contracts.GetAsync(buyer, contractId, ct)).Status == ContractStatus.Failed, "simulated failure is stored");
        await contracts.StartSignatureAsync(buyer, contractId, ct);
        await contracts.SimulateResultAsync(buyer, contractId, SignatureOutcome.Completed, ct);
        Check((await contracts.GetAsync(buyer, contractId, ct)).Status == ContractStatus.Signed, "retry is signed (simulated)");
        Check(await contracts.ReplayLastEventAsync(buyer, contractId, ct) == SignatureEventResult.Duplicate,
            "repeated signature event is ignored");

        Console.WriteLine($"SMOKE_CONTRACT_ID={contractId}");
        Console.WriteLine("SMOKE PASSED (workflow)");
    }

    private static async Task SignInAsync(HttpClient http, string userName, string password, CancellationToken ct)
    {
        var token = AntiforgeryToken().Match(await http.GetStringAsync("/login", ct)).Groups[1].Value;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = token,
            ["Input.UserName"] = userName,
            ["Input.Password"] = password
        });
        using var response = await http.PostAsync("/login", form, ct);
        Check(response.StatusCode == HttpStatusCode.Redirect, "login as buyer");
    }

    private static async Task ExpectStatusAsync(HttpClient http, string path, HttpStatusCode expected, CancellationToken ct)
    {
        using var response = await http.GetAsync(path, ct);
        Check(response.StatusCode == expected, $"GET {path} returns {(int)expected}");
    }

    private static async Task ExpectRejectedAsync<TException>(string name, Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException) { Check(true, name); return; }
        Check(false, name);
    }

    private static void Check(bool ok, string name)
    {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
        if (!ok)
            throw new InvalidOperationException($"Smoke check failed: {name}");
    }

    private static string? Option(string[] args, string name) =>
        Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
