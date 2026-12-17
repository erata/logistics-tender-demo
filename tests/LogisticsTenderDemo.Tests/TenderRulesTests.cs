using LogisticsTenderDemo.Core;

namespace LogisticsTenderDemo.Tests;

public class TenderRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    private static Tender NewTender(TenderStatus status = TenderStatus.Open)
    {
        var tender = Tender.Create(Guid.NewGuid(), "Paper rolls", "Oslo", "Turin", Now.AddDays(5), Now);
        if (status != TenderStatus.Draft) tender.Open(Now);
        if (status == TenderStatus.Closed) tender.Close();
        if (status == TenderStatus.Awarded) tender.Award(NewOffer(tender));
        return tender;
    }

    private static Offer NewOffer(Tender tender, decimal price = 100m, int days = 2) =>
        tender.SubmitOffer(Guid.NewGuid(), "Carrier", price, days, Now);

    [Theory]
    [InlineData(TenderStatus.Draft, TenderStatus.Open, true)]
    [InlineData(TenderStatus.Open, TenderStatus.Closed, true)]
    [InlineData(TenderStatus.Open, TenderStatus.Awarded, true)]
    [InlineData(TenderStatus.Closed, TenderStatus.Awarded, true)]
    [InlineData(TenderStatus.Draft, TenderStatus.Closed, false)]
    [InlineData(TenderStatus.Draft, TenderStatus.Awarded, false)]
    [InlineData(TenderStatus.Closed, TenderStatus.Open, false)]
    [InlineData(TenderStatus.Awarded, TenderStatus.Open, false)]
    [InlineData(TenderStatus.Awarded, TenderStatus.Closed, false)]
    public void Transition_table(TenderStatus from, TenderStatus to, bool allowed) =>
        Assert.Equal(allowed, Tender.CanMove(from, to));

    [Fact]
    public void Closed_tender_cannot_be_opened_again() =>
        Assert.Throws<RuleViolationException>(() => NewTender(TenderStatus.Closed).Open(Now));

    [Fact]
    public void Deadline_must_be_in_the_future() =>
        Assert.Throws<RuleViolationException>(() => Tender.Create(Guid.NewGuid(), "T", "A", "B", Now, Now));

    [Fact]
    public void Expired_draft_cannot_be_opened() =>
        Assert.Throws<RuleViolationException>(() => NewTender(TenderStatus.Draft).Open(Now.AddDays(5)));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Title_is_required(string title) =>
        Assert.Throws<RuleViolationException>(() => Tender.Create(Guid.NewGuid(), title, "A", "B", Now.AddDays(1), Now));

    [Theory]
    [InlineData(0)]
    [InlineData(-0.01)]
    [InlineData(10_000_000.01)]
    [InlineData(10.005)]
    public void Invalid_price_is_rejected(decimal price) =>
        Assert.Throws<RuleViolationException>(() => NewOffer(NewTender(), price: price));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(366)]
    public void Invalid_delivery_time_is_rejected(int days) =>
        Assert.Throws<RuleViolationException>(() => NewOffer(NewTender(), days: days));

    [Theory]
    [InlineData(TenderStatus.Draft)]
    [InlineData(TenderStatus.Closed)]
    [InlineData(TenderStatus.Awarded)]
    public void Offers_need_an_open_tender(TenderStatus status) =>
        Assert.Throws<RuleViolationException>(() => NewOffer(NewTender(status)));

    [Fact]
    public void Offer_at_or_after_the_deadline_is_rejected()
    {
        var tender = NewTender();
        Assert.Throws<RuleViolationException>(
            () => tender.SubmitOffer(Guid.NewGuid(), "Carrier", 100m, 2, tender.DeadlineUtc));
    }

    [Fact]
    public void Award_marks_exactly_the_selected_offer()
    {
        var tender = NewTender();
        var (first, second) = (NewOffer(tender), NewOffer(tender));

        tender.Award(second);

        Assert.Equal(TenderStatus.Awarded, tender.Status);
        Assert.False(first.IsWinner);
        Assert.True(second.IsWinner);
    }

    [Fact]
    public void Second_award_is_a_conflict_and_changes_nothing()
    {
        var tender = NewTender();
        var (first, second) = (NewOffer(tender), NewOffer(tender));
        tender.Award(first);

        Assert.Throws<ConflictException>(() => tender.Award(second));
        Assert.False(second.IsWinner);
    }

    [Fact]
    public void Offer_of_another_tender_cannot_win() =>
        Assert.Throws<RuleViolationException>(() => NewTender().Award(NewOffer(NewTender())));
}
