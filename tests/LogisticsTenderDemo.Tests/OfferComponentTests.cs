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
    public void OfferList_reloads_when_another_user_changes_the_tender()
    {
        _offers.Expect(TenderA).SetResult([]);
        var list = Render<OfferList>(p => p.Add(l => l.TenderId, TenderA));
        list.WaitForAssertion(() => Assert.Contains("No offers yet", list.Markup));

        _offers.Expect(TenderA).SetResult([Dto(TenderA, "New carrier")]);
        Services.GetRequiredService<TenderChangeNotifier>().Publish(TenderA);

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

        public TaskCompletionSource<IReadOnlyList<OfferDto>> Expect(Guid tenderId) =>
            _answers[tenderId] = new TaskCompletionSource<IReadOnlyList<OfferDto>>();

        public Task<IReadOnlyList<OfferDto>> ListAsync(Actor actor, Guid tenderId, OfferSort sort, CancellationToken ct) =>
            _answers[tenderId].Task;

        public Task<Guid> SubmitAsync(Actor actor, Guid tenderId, OfferInput input, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task AwardAsync(Actor actor, Guid offerId, CancellationToken ct) => throw new NotSupportedException();
    }
}
