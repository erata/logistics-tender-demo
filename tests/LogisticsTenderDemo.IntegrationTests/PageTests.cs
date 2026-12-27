using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Components.Pages;
using LogisticsTenderDemo.Components.Shared;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Integrations;
using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LogisticsTenderDemo.IntegrationTests.PostgresApp;

namespace LogisticsTenderDemo.IntegrationTests;

/// <summary>
/// Pages rendered by bUnit on top of the real services and the real database. Every service gets its own
/// <see cref="HookedDbFactory"/>, so a test decides exactly which read fails or waits. Calls through
/// <c>app</c> act as another user: they share only the database and the change notifier with the page.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class PageTests : BunitContext
{
    private readonly PostgresApp _app;
    private readonly HookedDbFactory _tenderDb;
    private readonly HookedDbFactory _offerDb;
    private readonly HookedDbFactory _contractDb;
    private readonly ShiftedClock _clock = new();
    private readonly TenderChangeNotifier _notifier;
    private readonly UnreliableProvider _provider = new();
    private readonly BunitAuthorizationContext _auth;
    private Action? _afterCommit;

    public PageTests(PostgresApp app)
    {
        DefaultWaitTimeout = TimeSpan.FromSeconds(10);
        _app = app;
        _tenderDb = new HookedDbFactory(app.Db);
        _offerDb = new HookedDbFactory(app.Db);
        _contractDb = new HookedDbFactory(app.Db);
        _notifier = app.Services.GetRequiredService<TenderChangeNotifier>();
        _notifier.Changed += OnCommitted; // Subscribed before any page, so it also runs before any page reloads.
        Services.AddSingleton(_notifier);
        Services.AddSingleton(AzureIntegrationStatus.None);
        Services.AddSingleton<TimeProvider>(_clock);
        Services.AddSingleton(app.Create<TenderService>(_tenderDb, _clock));
        Services.AddSingleton<IOfferService>(app.Create<OfferService>(_offerDb, _clock));
        Services.AddSingleton(app.Create<ContractService>(_contractDb, _provider));
        _auth = AddAuthorization();
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
    }

    [Fact]
    public async Task Saved_offer_is_not_reported_as_failed_when_the_refresh_fails()
    {
        var tenderId = await _app.OpenTenderAsync();
        var page = RenderTender(Alpha, tenderId);
        _afterCommit = FailReads;

        SubmitOffer(page);

        page.WaitForAssertion(() => Assert.Contains("Your change was saved", page.Markup));
        Assert.Empty(page.FindAll("[role=alert]"));
        Assert.True(string.IsNullOrEmpty(page.Find("#offer-price").GetAttribute("value"))); // A new, empty form.
        Assert.Equal(1, await OfferCountAsync(tenderId));
    }

    [Fact]
    public async Task Outdated_page_allows_no_change_until_a_refresh_succeeds()
    {
        var tenderId = await _app.OpenTenderAsync();
        var page = RenderTender(Buyer, tenderId);
        _tenderDb.BeforeCreate = () => throw new InvalidOperationException("Simulated outage");
        _notifier.Publish(tenderId);
        page.WaitForAssertion(() => Assert.True(Button(page, "Close tender").HasAttribute("disabled")));

        _tenderDb.BeforeCreate = null;
        Button(page, "Refresh").Click();

        page.WaitForAssertion(() => Assert.False(Button(page, "Close tender").HasAttribute("disabled")));
        Assert.Empty(page.FindAll(".warning"));
    }

    [Fact]
    public async Task Reason_of_a_failed_write_survives_a_failed_refresh()
    {
        var tenderId = await _app.OpenTenderAsync();
        var page = RenderTender(Alpha, tenderId);
        _clock.Offset = TimeSpan.FromDays(4); // The page is still open when the deadline passes.
        _tenderDb.BeforeCreate = () => throw new InvalidOperationException("Simulated outage");

        SubmitOffer(page);

        page.WaitForAssertion(() =>
            Assert.Contains("The submission deadline has passed.", page.Find("[role=alert]").TextContent));
        Assert.DoesNotContain("Your change was saved", page.Markup);
        Assert.Equal(0, await OfferCountAsync(tenderId));
    }

    [Fact]
    public async Task Conflict_shows_its_reason_and_the_current_state()
    {
        var tenderId = await _app.OpenTenderAsync();
        await _app.SubmitAsync(Alpha, tenderId, 100m, 2);
        var winner = await _app.SubmitAsync(Beta, tenderId, 90m, 3);
        var page = RenderTender(Buyer, tenderId);
        page.WaitForElements("article button", 2);
        // Another buyer is faster, and this page does not hear about it.
        var silent = new TenderChangeNotifier(NullLogger<TenderChangeNotifier>.Instance);
        await _app.Create<OfferService>(silent).AwardAsync(Buyer, winner, default);

        page.FindAll("article button")[1].Click();

        page.WaitForAssertion(() => Assert.Contains("already been awarded", page.Find("[role=alert]").TextContent));
        page.WaitForAssertion(() => Assert.Equal("Awarded", Status(page)));
    }

    [Fact]
    public async Task Change_by_another_user_during_the_own_refresh_is_not_lost()
    {
        var tenderId = await _app.OpenTenderAsync();
        var offerId = await _app.SubmitAsync(Alpha, tenderId, 100m, 2);
        var page = RenderTender(Buyer, tenderId);
        using var gate = new Gate();
        _contractDb.BeforeCreate = gate.WaitAsync;

        // Closing reloads the page twice: for the own notification and after the change. Both reads have
        // loaded the tender as "Closed" and now wait in their second query.
        var click = page.Find("button.secondary").ClickAsync();
        await gate.EnteredAsync(2);
        _contractDb.BeforeCreate = null;
        await _app.Async<IOfferService>(s => s.AwardAsync(Buyer, offerId, default));
        page.WaitForAssertion(() => Assert.Equal("Awarded", Status(page)));

        gate.Open(); // The older reads finish last and must not bring "Closed" back.
        await click;
        Assert.Equal("Awarded", Status(page));
    }

    [Fact]
    public async Task Expired_tender_shows_a_notice_instead_of_the_offer_form()
    {
        var tenderId = await _app.OpenTenderAsync();
        _clock.Offset = TimeSpan.FromDays(4);

        var page = RenderTender(Alpha, tenderId);

        Assert.Contains("The submission deadline has passed", page.Markup);
        Assert.Empty(page.FindAll("#offer-price"));
        Assert.Equal("Open", Status(page)); // The deadline does not change the status.
    }

    [Fact]
    public async Task Form_disappears_when_the_deadline_passed_while_the_page_was_open()
    {
        var tenderId = await _app.OpenTenderAsync();
        var page = RenderTender(Alpha, tenderId);
        Assert.Single(page.FindAll("#offer-price"));
        _clock.Offset = TimeSpan.FromDays(4);

        SubmitOffer(page);

        page.WaitForAssertion(() => Assert.Contains("deadline has passed", page.Find("[role=alert]").TextContent));
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#offer-price")));
        Assert.Equal(0, await OfferCountAsync(tenderId));
    }

    [Fact]
    public async Task Contract_created_in_another_circuit_appears_on_an_open_tender_page()
    {
        var tenderId = await _app.OpenTenderAsync();
        var offerId = await _app.SubmitAsync(Alpha, tenderId, 100m, 2);
        await _app.Async<IOfferService>(s => s.AwardAsync(Buyer, offerId, default));
        var page = RenderTender(Buyer, tenderId);
        Assert.Contains("Create contract draft", page.Markup);

        var contractId = await _app.Async<ContractService, Guid>(s => s.CreateDraftAsync(Buyer, tenderId, default));

        page.WaitForAssertion(() => Assert.Equal($"/contracts/{contractId}", page.Find("a.button").GetAttribute("href")));
        Assert.DoesNotContain("Create contract draft", page.Markup);
    }

    [Fact]
    public async Task Signature_result_appears_on_the_open_contract_page_of_the_carrier()
    {
        var contractId = await _app.PendingContractAsync();
        var page = RenderContract(Alpha, contractId);
        Assert.Equal("Signature pending", Status(page));

        await _app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, contractId, SignatureOutcome.Completed, default));

        page.WaitForAssertion(() => Assert.Equal("Signed (simulated)", Status(page)));
    }

    [Fact]
    public async Task Failed_provider_call_is_explained_and_can_be_repeated_on_the_page()
    {
        var contractId = await _app.PendingContractAsync();
        await _app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, contractId, SignatureOutcome.Failed, default));
        var page = RenderContract(Buyer, contractId);
        _provider.Fails = true;

        Button(page, "Retry simulated signature").Click();
        page.WaitForAssertion(() =>
            Assert.Contains("is saved, but it could not be sent", page.Find("[role=alert]").TextContent));
        page.WaitForAssertion(() => Assert.Equal("Signature pending", Status(page)));

        _provider.Fails = false;
        Button(page, "Send request again").Click();
        page.WaitForAssertion(() => Assert.Contains("The same request was sent again", page.Markup));
        Assert.Empty(page.FindAll("[role=alert]"));
    }

    private static IElement Button<T>(IRenderedComponent<T> page, string text) where T : IComponent =>
        page.FindAll("button").Single(b => b.TextContent == text);

    private IRenderedComponent<TenderDetails> RenderTender(Actor actor, Guid tenderId)
    {
        SignIn(actor);
        var page = Render<TenderDetails>(p => p.Add(t => t.TenderId, tenderId));
        page.WaitForElement(".badge");
        page.WaitForAssertion(() => Assert.DoesNotContain("Loading", page.Markup));
        return page;
    }

    private IRenderedComponent<ContractDetails> RenderContract(Actor actor, Guid contractId)
    {
        SignIn(actor);
        var page = Render<ContractDetails>(p => p.Add(c => c.ContractId, contractId));
        page.WaitForElement(".badge");
        return page;
    }

    private void SignIn(Actor actor)
    {
        _auth.SetAuthorized(actor.UserName);
        _auth.SetRoles(actor.Role);
        _auth.SetClaims([.. DemoAccounts.ToPrincipal(actor).Claims]);
    }

    private static void SubmitOffer(IRenderedComponent<TenderDetails> page)
    {
        page.Find("#offer-price").Change("950.50");
        page.Find("#offer-days").Change("3");
        page.Find("form").Submit();
    }

    private static string Status<T>(IRenderedComponent<T> page) where T : IComponent =>
        page.Find("dl.details .badge").Text();

    private async Task<int> OfferCountAsync(Guid tenderId)
    {
        await using var db = await _app.Db.CreateDbContextAsync();
        return await db.Offers.CountAsync(o => o.TenderId == tenderId);
    }

    private void FailReads()
    {
        foreach (var db in new[] { _tenderDb, _offerDb, _contractDb })
            db.BeforeCreate = () => throw new InvalidOperationException("Simulated outage");
    }

    private void OnCommitted(Guid tenderId) => _afterCommit?.Invoke();

    protected override void Dispose(bool disposing)
    {
        _notifier.Changed -= OnCommitted;
        base.Dispose(disposing);
    }

    /// <summary>Lets a test stop operations at a known point and continue them later.</summary>
    private sealed class Gate : IDisposable
    {
        private readonly SemaphoreSlim _entered = new(0);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Open() => _open.SetResult();

        public Task WaitAsync()
        {
            _entered.Release();
            return _open.Task;
        }

        public async Task EnteredAsync(int count)
        {
            for (var i = 0; i < count; i++)
                Assert.True(await _entered.WaitAsync(TimeSpan.FromSeconds(10)), $"Only {i} of {count} operations arrived.");
        }

        public void Dispose() => _entered.Dispose();
    }

    private sealed class HookedDbFactory(IDbContextFactory<AppDbContext> inner) : IDbContextFactory<AppDbContext>
    {
        public Func<Task>? BeforeCreate { get; set; }

        public AppDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<AppDbContext> CreateDbContextAsync(CancellationToken ct)
        {
            if (BeforeCreate is { } hook)
                await hook();
            return await inner.CreateDbContextAsync(ct);
        }
    }

    private sealed class UnreliableProvider : ISignatureProvider
    {
        public bool Fails { get; set; }

        public Task SubmitAsync(SignatureRequest request, CancellationToken cancellationToken) =>
            Fails ? throw new HttpRequestException("Simulated timeout") : Task.CompletedTask;
    }

    private sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }
}
