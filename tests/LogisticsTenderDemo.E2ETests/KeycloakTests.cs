using LogisticsTenderDemo.Data;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace LogisticsTenderDemo.E2ETests;

// Explicit opt-in: this needs the separate Keycloak Compose stack and its generated credentials.
public class KeycloakTests
{
    private sealed class KeycloakFactAttribute : FactAttribute
    {
        public KeycloakFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KEYCLOAK_TEST_DIR")))
                Skip = "Start the local Keycloak stack first. See docs/keycloak.md.";
        }
    }

    [KeycloakFact]
    public async Task Keycloak_sign_in_isolates_offers_and_sign_out_ends_both_sessions()
    {
        var root = Environment.GetEnvironmentVariable("KEYCLOAK_TEST_DIR")!;
        var passwords = File.ReadAllLines(Path.Combine(root, ".env.keycloak"))
            .Select(line => line.Split('=', 2)).Where(parts => parts.Length == 2 && parts[0].EndsWith("_PASSWORD"))
            .ToDictionary(parts => parts[0], parts => parts[1]);
        var port = File.ReadLines(Path.Combine(root, ".env")).FirstOrDefault(s => s.StartsWith("WEB_PORT="))?.Split('=')[1] ?? "8080";
        var baseUrl = $"http://localhost:{int.Parse(port)}";
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome" });
        var page = await browser.NewPageAsync(new() { BaseURL = baseUrl });
        var login = page.GetByRole(AriaRole.Link, new() { Name = "Sign in with Keycloak" });
        var endpoint = $"/api/tenders/{DemoData.OpenTenderId}/offers";
        foreach (var (name, key) in new[] { ("buyer", "BUYER"), ("carrier-alpha", "ALPHA"), ("carrier-beta", "BETA") })
        {
            await page.GotoAsync("/tenders");
            await Expect(page.Locator("#password")).ToHaveCountAsync(0);
            await login.ClickAsync();
            await Expect(page.Locator("#username")).ToBeVisibleAsync();
            Assert.Equal("http://localhost:8180", new Uri(page.Url).GetLeftPart(UriPartial.Authority));
            await page.Locator("#username").FillAsync(name);
            await page.Locator("#password").FillAsync(passwords[key + "_PASSWORD"]);
            await page.Locator("#kc-login").ClickAsync();
            await Expect(page).ToHaveURLAsync(baseUrl + "/tenders");
            var offers = await page.Context.APIRequest.GetAsync(baseUrl + endpoint);
            Assert.True(offers.Ok);
            var json = await offers.TextAsync();
            Assert.Equal(key != "BETA", json.Contains("Alpha Freight"));
            Assert.Equal(key != "ALPHA", json.Contains("Beta Cargo"));
            await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
            await Expect(login).ToBeVisibleAsync();
            Assert.Equal(401, (await page.Context.APIRequest.GetAsync(baseUrl + endpoint)).Status);
        }
    }
}
