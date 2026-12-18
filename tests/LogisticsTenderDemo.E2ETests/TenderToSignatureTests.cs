using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.IntegrationTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace LogisticsTenderDemo.E2ETests;

/// <summary>The app on a real port, because a browser cannot reach the in-memory test server.</summary>
public sealed class BrowserApp : PostgresApp
{
    public BrowserApp() => UseKestrel(0);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // app.css and blazor.web.js come from the build output. Outside Development, only a published app has them.
        builder.UseStaticWebAssets();
    }
}

/// <summary>
/// One business workflow with real browsers: sign-in, SignalR circuits, forms and live updates. Rules and
/// edge cases are covered by the faster tests. Uses the installed Google Chrome, so nothing is downloaded.
/// Set SCREENSHOT_DIR to save the pictures that the README shows.
/// </summary>
public sealed class TenderToSignatureTests(BrowserApp app) : IClassFixture<BrowserApp>
{
    private const string Title = "Solar panels, 8 pallets";

    [Fact]
    public async Task Buyer_and_carriers_go_from_a_new_tender_to_a_signed_contract()
    {
        using var playwright = await Playwright.CreateAsync();
        // English UI language, so date inputs look the same on every machine.
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Args = ["--lang=en-US"] });

        var buyer = await SignInAsync(browser, PostgresApp.Buyer);
        await buyer.GotoAsync("/tenders");
        await WaitForCircuitAsync(buyer, "Create draft");
        await buyer.GetByLabel("Title").FillAsync(Title);
        await buyer.GetByLabel("Origin").FillAsync("Rotterdam");
        await buyer.GetByLabel("Destination").FillAsync("Prague");
        await buyer.GetByLabel("Deadline (UTC)").FillAsync(DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-ddTHH:mm"));
        await ClickAsync(buyer, "Create draft");
        await ClickAsync(buyer, "Open for offers");
        await Expect(Status(buyer)).ToHaveTextAsync("Open");
        var tenderUrl = new Uri(buyer.Url).PathAndQuery;

        var alpha = await SignInAsync(browser, PostgresApp.Alpha);
        await SubmitOfferAsync(alpha, tenderUrl, "1480.00", "4");
        var beta = await SignInAsync(browser, PostgresApp.Beta);
        await SubmitOfferAsync(beta, tenderUrl, "1725.50", "2");
        await Expect(beta.GetByRole(AriaRole.Article)).ToHaveCountAsync(1); // Beta does not see Alpha's offer.
        await ScreenshotAsync(beta, "carrier-offer");

        // The buyer has not reloaded: both offers arrived through the change notifier.
        var cards = buyer.GetByRole(AriaRole.Article);
        await Expect(cards).ToHaveCountAsync(2);
        await Expect(cards.First).ToContainTextAsync("1,480.00 EUR");
        await ScreenshotAsync(buyer, "compare-offers");
        await buyer.GetByLabel("Sort by").SelectOptionAsync("DeliveryTime");
        await Expect(cards.First).ToContainTextAsync("2 days");

        await ClickAsync(buyer, $"Award to {PostgresApp.Beta.CarrierName}");
        await Expect(Status(buyer)).ToHaveTextAsync("Awarded");
        await Expect(beta.GetByText("Winning offer")).ToBeVisibleAsync();
        await ScreenshotAsync(beta, "carrier-won");
        await Expect(Status(alpha)).ToHaveTextAsync("Awarded");
        await Expect(alpha.GetByText("Winning offer")).ToHaveCountAsync(0);

        await ClickAsync(buyer, "Create contract draft");
        await ClickAsync(buyer, "Approve contract");
        await ClickAsync(buyer, "Start simulated signature");
        await Expect(Status(buyer)).ToHaveTextAsync("Signature pending");
        await ScreenshotAsync(buyer, "signature-pending");
        await beta.GetByRole(AriaRole.Link, new() { Name = "Open contract" }).ClickAsync();
        await Expect(Status(beta)).ToHaveTextAsync("Signature pending");

        await ClickAsync(buyer, "Simulate success");
        await Expect(Status(buyer)).ToHaveTextAsync("Signed (simulated)");
        await Expect(Status(beta)).ToHaveTextAsync("Signed (simulated)");
        await ClickAsync(buyer, "Repeat last event");
        await Expect(buyer.GetByText("Duplicate event ignored")).ToBeVisibleAsync();
        await Expect(buyer.Locator(".history li")).ToHaveCountAsync(4);
        await ScreenshotAsync(buyer, "signed-contract");

        await buyer.GotoAsync("/tenders");
        await Expect(buyer.GetByRole(AriaRole.Link, new() { Name = Title })).ToBeVisibleAsync();
        await WaitForCircuitAsync(buyer, "Create draft");
        await ScreenshotAsync(buyer, "tender-list");
    }

    /// <summary>Every user gets an isolated browser context with its own cookies.</summary>
    private async Task<IPage> SignInAsync(IBrowser browser, Actor actor)
    {
        var context = await browser.NewContextAsync(new()
        {
            BaseURL = app.ClientOptions.BaseAddress.ToString(),
            ViewportSize = new() { Width = 1100, Height = 760 }
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync("/login");
        await page.GetByLabel("Account").SelectOptionAsync(actor.UserName);
        await page.GetByLabel("Password").FillAsync(PostgresApp.Password);
        await ClickAsync(page, "Sign in");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard" })).ToBeVisibleAsync();
        return page;
    }

    private static async Task SubmitOfferAsync(IPage page, string tenderUrl, string price, string days)
    {
        await page.GotoAsync(tenderUrl);
        await WaitForCircuitAsync(page, "Submit offer");
        await page.GetByLabel("Price (EUR)").FillAsync(price);
        await page.GetByLabel("Delivery time (days)").FillAsync(days);
        await ClickAsync(page, "Submit offer");
        await Expect(page.GetByRole(AriaRole.Article)).ToHaveCountAsync(1);
        await Expect(page.GetByLabel("Price (EUR)")).ToHaveValueAsync("");
    }

    /// <summary>Buttons are enabled when the circuit is connected. Text that is typed earlier would be lost.</summary>
    private static Task WaitForCircuitAsync(IPage page, string button) =>
        Expect(page.GetByRole(AriaRole.Button, new() { Name = button })).ToBeEnabledAsync();

    private static Task ClickAsync(IPage page, string button) =>
        page.GetByRole(AriaRole.Button, new() { Name = button, Exact = true }).ClickAsync();

    private static ILocator Status(IPage page) => page.Locator("dl.details .badge");

    private static async Task ScreenshotAsync(IPage page, string name)
    {
        if (Environment.GetEnvironmentVariable("SCREENSHOT_DIR") is not { Length: > 0 } directory)
            return;
        // Browser extensions and local filtering software can add elements outside <body>.
        await page.EvaluateAsync("() => document.querySelectorAll('html > :not(head, body)').forEach(e => e.remove())");
        await page.ScreenshotAsync(new() { Path = Path.Combine(directory, $"{name}.png"), FullPage = true });
    }
}
