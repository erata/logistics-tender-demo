using Bunit;
using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Components.Shared;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace LogisticsTenderDemo.Tests;

public sealed class OfferComponentTests : BunitContext
{
    private static readonly Guid TenderA = Guid.NewGuid();
    private static readonly Guid TenderB = Guid.NewGuid();
    private readonly FakeOfferService _offers = new();

    public OfferComponentTests()
    {
        Services.AddSingleton<IOfferService>(_offers);
        Services.AddSingleton<TenderChangeNotifier>();
        var auth = AddAuthorization();
        auth.SetAuthorized("buyer");
        auth.SetClaims([.. DemoAccounts.ToPrincipal(DemoAccounts.All[0]).Claims]);
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
    }

    private TenderChangeNotifier Notifier => Services.GetRequiredService<TenderChangeNotifier>();

    private static OfferDto Dto(Guid tenderId, string carrier, bool isWinner = false) =>
        new(Guid.NewGuid(), tenderId, carrier, 1234.5m, 1, DateTimeOffset.UnixEpoch, isWinner);

    [Fact]
    public void OfferForm_shows_validation_messages_and_does_not_submit()
    {
        var submitted = 0;
        var form = Render<OfferForm>(p => p.Add(f => f.CarrierName, "Alpha").Add(f => f.OnSubmit, _ => submitted++));

        form.Find("#offer-price").Change("-5");
        form.Find("#offer-days").Change("0");
        form.Find("form").Submit();

        Assert.Equal(2, form.FindAll(".validation-message").Count);
        Assert.Equal(0, submitted);
    }

    [Fact]
    public void OfferForm_cannot_be_submitted_before_the_page_is_interactive()
    {
        SetRendererInfo(new RendererInfo("Static", isInteractive: false));
        var form = Render<OfferForm>(p => p.Add(f => f.CarrierName, "Alpha"));
        Assert.True(form.Find("button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task OfferForm_ignores_a_second_submit_while_the_first_one_runs()
    {
        var gate = new TaskCompletionSource();
        var submitted = new List<OfferInput>();
        var form = Render<OfferForm>(p => p
            .Add(f => f.CarrierName, "Alpha")
            .Add(f => f.OnSubmit, async input => { submitted.Add(input); await gate.Task; }));
        form.Find("#offer-price").Change("950.50");
        form.Find("#offer-days").Change("3");

        var first = form.Find("form").SubmitAsync();
        form.WaitForAssertion(() => Assert.True(form.Find("button").HasAttribute("disabled")));
        await form.Find("form").SubmitAsync();

        var input = Assert.Single(submitted);
        Assert.Equal(950.50m, input.PriceEur);
        gate.SetResult();
        await first;
        form.WaitForAssertion(() => Assert.False(form.Find("button").HasAttribute("disabled")));
    }

    [Fact]
    public async Task OfferForm_submits_the_values_from_the_moment_of_the_click()
    {
        var gate = new TaskCompletionSource();
        OfferInput? submitted = null;
        var form = Render<OfferForm>(p => p
            .Add(f => f.CarrierName, "Alpha")
            .Add(f => f.OnSubmit, async input => { submitted = input; await gate.Task; }));
        form.Find("#offer-price").Change("1000");
        form.Find("#offer-days").Change("3");

        var submit = form.Find("form").SubmitAsync();
        form.WaitForAssertion(() => Assert.True(form.Find("fieldset").HasAttribute("disabled")));
        form.Find("#offer-price").Change("1"); // Was already on its way when the fields were disabled.

        Assert.Equal(1000m, submitted!.PriceEur);
        gate.SetResult();
        await submit;
    }

    [Fact]
    public void OfferList_shows_loading_then_empty_state()
    {
        var pending = _offers.Expect(TenderA);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));
        Assert.Contains("Loading offers", list.Markup);

        pending.SetResult([]);
        list.WaitForAssertion(() => Assert.Contains("No offers yet", list.Markup));
    }

    [Fact]
    public void OfferList_shows_a_generic_message_for_unexpected_errors()
    {
        _offers.Expect(TenderA).SetException(new InvalidOperationException("secret detail"));
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));

        list.WaitForAssertion(() => Assert.Contains("Something went wrong", list.Find("[role=alert]").TextContent));
        Assert.DoesNotContain("secret detail", list.Markup);
    }

    [Fact]
    public void OfferList_raises_the_selected_offer()
    {
        var (cheap, fast) = (Dto(TenderA, "Cheap"), Dto(TenderA, "Fast"));
        _offers.Expect(TenderA).SetResult([cheap, fast]);
        OfferDto? selected = null;
        var list = Render<OfferList>(p => p
            .Add(l => l.TenderId, TenderA).Add(l => l.CanAward, true).Add(l => l.OnAward, o => selected = o));

        list.WaitForElements("article button")[1].Click();

        Assert.Equal(fast, selected);
    }

    [Fact]
    public void OfferList_ignores_a_late_answer_for_the_previous_tender()
    {
        var slow = _offers.Expect(TenderA);
        var quick = _offers.Expect(TenderB);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));
        list.Render(p => p.Add(l => l.TenderId, TenderB));

        quick.SetResult([Dto(TenderB, "Current")]);
        list.WaitForAssertion(() => Assert.Contains("Current", list.Markup));
        slow.SetResult([Dto(TenderA, "Outdated")]);

        Assert.DoesNotContain("Outdated", list.Markup);
    }

    [Fact]
    public void OfferList_ignores_a_late_error_for_the_previous_tender()
    {
        var slow = _offers.Expect(TenderA);
        _offers.Expect(TenderB).SetResult([Dto(TenderB, "Current")]);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));
        list.Render(p => p.Add(l => l.TenderId, TenderB));

        list.InvokeAsync(() => slow.SetException(new InvalidOperationException("Outdated failure")));
        list.Render();

        Assert.Contains("Current", list.Markup);
        Assert.Empty(list.FindAll("[role=alert], .warning"));
    }

    [Fact]
    public void OfferList_shows_the_newest_of_two_overlapping_refreshes()
    {
        _offers.Expect(TenderA).SetResult([]);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));
        var older = _offers.Expect(TenderA);
        Notifier.Publish(TenderA);
        var newer = _offers.Expect(TenderA);
        Notifier.Publish(TenderA);

        newer.SetResult([Dto(TenderA, "Newer answer")]);
        list.WaitForAssertion(() => Assert.Contains("Newer answer", list.Markup));
        list.InvokeAsync(() => older.SetResult([Dto(TenderA, "Older answer")]));

        Assert.DoesNotContain("Older answer", list.Markup);
    }

    [Fact]
    public void OfferList_keeps_its_offers_and_warns_when_a_refresh_fails()
    {
        _offers.Expect(TenderA).SetResult([Dto(TenderA, "Known carrier")]);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));

        _offers.Expect(TenderA).SetException(new InvalidOperationException("secret detail"));
        Notifier.Publish(TenderA);

        list.WaitForAssertion(() => Assert.Contains("may show outdated data", list.Find(".warning").TextContent));
        Assert.Contains("Known carrier", list.Markup);

        _offers.Expect(TenderA).SetResult([Dto(TenderA, "Known carrier")]);
        Notifier.Publish(TenderA);
        list.WaitForAssertion(() => Assert.Empty(list.FindAll(".warning")));
    }

    [Fact]
    public void OfferList_allows_no_award_on_outdated_offers_until_a_refresh_succeeds()
    {
        _offers.Expect(TenderA).SetResult([Dto(TenderA, "Known carrier")]);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA).Add(l => l.CanAward, true));
        Assert.False(list.Find("article button").HasAttribute("disabled"));

        _offers.Expect(TenderA).SetException(new InvalidOperationException("Simulated outage"));
        Notifier.Publish(TenderA);
        list.WaitForAssertion(() => Assert.True(list.Find("article button").HasAttribute("disabled")));

        var refresh = _offers.Expect(TenderA);
        list.Find(".warning button").Click();
        Assert.True(list.Find("article button").HasAttribute("disabled")); // Still outdated while it loads.
        refresh.SetResult([Dto(TenderA, "Known carrier")]);
        list.WaitForAssertion(() => Assert.False(list.Find("article button").HasAttribute("disabled")));
        Assert.Empty(list.FindAll(".warning"));
    }

    [Fact]
    public async Task Disposed_OfferList_cancels_its_request_and_stops_listening()
    {
        var pending = _offers.Expect(TenderA);
        Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));

        await DisposeComponentsAsync();
        Notifier.Publish(TenderA);

        var token = Assert.Single(_offers.ListCalls); // The notification started no second request.
        Assert.True(token.IsCancellationRequested);
        pending.SetResult([]); // A late answer after disposal is harmless.
    }

    [Fact]
    public void OfferList_reloads_when_another_user_changes_the_tender()
    {
        _offers.Expect(TenderA).SetResult([]);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));
        list.WaitForAssertion(() => Assert.Contains("No offers yet", list.Markup));

        _offers.Expect(TenderA).SetResult([Dto(TenderA, "New carrier")]);
        Notifier.Publish(TenderA);

        list.WaitForAssertion(() => Assert.Contains("New carrier", list.Markup));
    }

    [Fact]
    public void Winning_offer_has_no_award_button()
    {
        var card = Render<OfferCard>(p => p.Add(c => c.Offer, Dto(TenderA, "Alpha", isWinner: true)).Add(c => c.CanSelect, true));

        Assert.Empty(card.FindAll("button"));
        Assert.Contains("1,234.50 EUR", card.Markup);
    }

    private sealed class FakeOfferService : IOfferService
    {
        private readonly Dictionary<Guid, TaskCompletionSource<IReadOnlyList<OfferDto>>> _answers = [];

        /// <summary>The cancellation token of every list request, in order.</summary>
        public List<CancellationToken> ListCalls { get; } = [];

        public TaskCompletionSource<IReadOnlyList<OfferDto>> Expect(Guid tenderId) =>
            _answers[tenderId] = new TaskCompletionSource<IReadOnlyList<OfferDto>>();

        public Task<IReadOnlyList<OfferDto>> ListAsync(Actor actor, Guid tenderId, OfferSort sort, CancellationToken ct)
        {
            ListCalls.Add(ct);
            return _answers[tenderId].Task;
        }

        public Task<Guid> SubmitAsync(Actor actor, Guid tenderId, OfferInput input, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task AwardAsync(Actor actor, Guid offerId, CancellationToken ct) => throw new NotSupportedException();
    }
}
