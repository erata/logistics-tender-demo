using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static LogisticsTenderDemo.IntegrationTests.PostgresApp;

namespace LogisticsTenderDemo.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class WorkflowTests(PostgresApp app)
{
    [Fact]
    public async Task Migrations_match_the_model()
    {
        await using var db = await app.Db.CreateDbContextAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Seeding_twice_adds_nothing()
    {
        await using var db = await app.Db.CreateDbContextAsync();
        await DemoData.SeedAsync(db, default);
        await DemoData.SeedAsync(db, default);

        Assert.Equal(2, await db.Tenders.CountAsync(t => t.Id == DemoData.OpenTenderId || t.Id == DemoData.DraftTenderId));
        Assert.Equal(2, await db.Offers.CountAsync(o => o.TenderId == DemoData.OpenTenderId));
    }

    [Fact]
    public async Task Offers_can_be_sorted_by_price_and_delivery_time()
    {
        var tenderId = await app.OpenTenderAsync();
        var cheap = await app.SubmitAsync(Alpha, tenderId, 100.10m, 9);
        var fast = await app.SubmitAsync(Beta, tenderId, 250m, 1);

        var byPrice = await app.Async<IOfferService, IReadOnlyList<OfferDto>>(
            s => s.ListAsync(Buyer, tenderId, OfferSort.Price, default));
        var byTime = await app.Async<IOfferService, IReadOnlyList<OfferDto>>(
            s => s.ListAsync(Buyer, tenderId, OfferSort.DeliveryTime, default));

        Assert.Equal([cheap, fast], byPrice.Select(o => o.Id));
        Assert.Equal([fast, cheap], byTime.Select(o => o.Id));
        Assert.Equal(100.10m, byPrice[0].PriceEur);
    }

    [Fact]
    public async Task Offer_for_a_closed_tender_is_rejected()
    {
        var tenderId = await app.OpenTenderAsync();
        await app.Async<TenderService>(s => s.CloseAsync(Buyer, tenderId, default));
        await Assert.ThrowsAsync<RuleViolationException>(() => app.SubmitAsync(Alpha, tenderId, 100m, 2));
    }

    [Fact]
    public async Task Closing_waits_for_a_running_submission()
    {
        var tenderId = await app.OpenTenderAsync();
        Task? close = null;
        // SubmitAsync reads the clock after it has loaded the tender, so this runs in the critical moment.
        var clock = new CallbackClock(() =>
        {
            close = Task.Run(() => app.Async<TenderService>(s => s.CloseAsync(Buyer, tenderId, default)));
            Assert.False(close.Wait(TimeSpan.FromSeconds(1)), "The tender was closed during the submission.");
        });
        var offers = new OfferService(app.Db, clock, new TenderChangeNotifier(NullLogger<TenderChangeNotifier>.Instance),
            NullLogger<OfferService>.Instance);

        await offers.SubmitAsync(Alpha, tenderId, new OfferInput { PriceEur = 100m, DeliveryDays = 2 }, default);

        await close!.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(false)] // Different offers: the partial unique index decides.
    [InlineData(true)]  // The same offer twice: the xmin check decides.
    public async Task Parallel_awards_produce_one_winner_and_one_conflict(bool sameOffer)
    {
        for (var round = 0; round < 5; round++)
        {
            var tenderId = await app.OpenTenderAsync();
            var first = await app.SubmitAsync(Alpha, tenderId, 100m, 2);
            var second = await app.SubmitAsync(Beta, tenderId, 90m, 3);
            Guid[] offers = [first, sameOffer ? first : second];

            var results = await Task.WhenAll(offers.Select(id => Task.Run(() =>
                Record.ExceptionAsync(() => app.Async<IOfferService>(s => s.AwardAsync(Buyer, id, default))))));

            Assert.Single(results, r => r is null);
            Assert.Single(results, r => r is ConflictException);
            await using var db = await app.Db.CreateDbContextAsync();
            Assert.Equal(1, await db.Offers.CountAsync(o => o.TenderId == tenderId && o.IsWinner));
        }
    }

    [Fact]
    public async Task Stale_tender_update_is_detected_by_xmin()
    {
        var tenderId = await app.OpenTenderAsync();
        await using var first = await app.Db.CreateDbContextAsync();
        await using var second = await app.Db.CreateDbContextAsync();
        var mine = await first.Tenders.SingleAsync(t => t.Id == tenderId);
        var theirs = await second.Tenders.SingleAsync(t => t.Id == tenderId);

        theirs.Close();
        await second.SaveChangesAsync();
        mine.Close();

        await Assert.ThrowsAsync<ConflictException>(() => first.SaveOrConflictAsync("conflict", default));
    }

    [Fact]
    public async Task Database_itself_refuses_a_second_winner_and_a_negative_price()
    {
        var tenderId = await app.OpenTenderAsync();
        await app.SubmitAsync(Alpha, tenderId, 100m, 2);
        await app.SubmitAsync(Beta, tenderId, 90m, 3);
        await using var db = await app.Db.CreateDbContextAsync();

        var winners = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlAsync($"""UPDATE "Offers" SET "IsWinner" = true WHERE "TenderId" = {tenderId}"""));
        Assert.Equal("UX_Offers_OneWinnerPerTender", winners.ConstraintName);

        var price = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlAsync($"""UPDATE "Offers" SET "PriceEur" = -1 WHERE "TenderId" = {tenderId}"""));
        Assert.Equal("CK_Offers_Price", price.ConstraintName);
    }

    [Fact]
    public async Task Only_one_contract_per_tender()
    {
        var contractId = await app.PendingContractAsync();
        var contract = await app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, contractId, default));
        await Assert.ThrowsAsync<ConflictException>(() =>
            app.Async<ContractService, Guid>(s => s.CreateDraftAsync(Buyer, contract.TenderId, default)));
    }

    [Fact]
    public async Task Parallel_delivery_of_one_event_changes_the_state_once()
    {
        var id = await app.PendingContractAsync();
        var contract = await app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default));
        var e = new SignatureEvent($"evt-{Guid.NewGuid():N}", contract.SignatureRequestId!, SignatureOutcome.Completed);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            app.Async<ContractService, SignatureEventResult>(s => s.HandleSignatureEventAsync(e, default)))));

        Assert.Single(results, SignatureEventResult.Applied);
        Assert.Equal(5, results.Count(r => r == SignatureEventResult.Duplicate));
        var history = await app.Async<ContractService, IReadOnlyList<AuditDto>>(s => s.GetHistoryAsync(Buyer, id, default));
        Assert.Equal(["Draft", "Approved", "SignaturePending", "Signed"], history.Select(h => h.ToStatus));
    }

    [Fact]
    public async Task Late_and_wrong_events_do_not_touch_a_retried_contract()
    {
        var id = await app.PendingContractAsync();
        var firstRequest = (await GetAsync(id)).SignatureRequestId!;
        var failed = new SignatureEvent($"evt-{Guid.NewGuid():N}", firstRequest, SignatureOutcome.Failed);
        Assert.Equal(SignatureEventResult.Applied, await HandleAsync(failed));
        await app.Async<ContractService>(s => s.StartSignatureAsync(Buyer, id, default));

        // The old event again, a new event for the old request, and a reused event ID with other content.
        Assert.Equal(SignatureEventResult.Duplicate, await HandleAsync(failed));
        await Assert.ThrowsAsync<RuleViolationException>(() => HandleAsync(failed with { EventId = "evt-other" }));
        await Assert.ThrowsAsync<ConflictException>(() => HandleAsync(failed with { Outcome = SignatureOutcome.Completed }));

        var contract = await GetAsync(id);
        Assert.Equal((ContractStatus.SignaturePending, 2), (contract.Status, contract.SignatureAttempt));
    }

    [Fact]
    public async Task Failed_provider_call_leaves_a_request_that_can_be_sent_again()
    {
        var provider = new FlakyProvider();
        var service = new ContractService(app.Db, provider, TimeProvider.System, NullLogger<ContractService>.Instance);
        var id = await app.PendingContractAsync();
        await app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, id, SignatureOutcome.Failed, default));

        await Assert.ThrowsAsync<HttpRequestException>(() => service.StartSignatureAsync(Buyer, id, default));
        Assert.Equal(ContractStatus.SignaturePending, (await GetAsync(id)).Status);

        await service.ResubmitSignatureAsync(Buyer, id, default);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(provider.Requests[0], provider.Requests[1]); // Same request ID and idempotency key.
    }

    private Task<ContractDto> GetAsync(Guid id) =>
        app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default));

    private Task<SignatureEventResult> HandleAsync(SignatureEvent e) =>
        app.Async<ContractService, SignatureEventResult>(s => s.HandleSignatureEventAsync(e, default));

    private sealed class CallbackClock(Action onRead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            onRead();
            return base.GetUtcNow();
        }
    }

    private sealed class FlakyProvider : ISignatureProvider
    {
        public List<SignatureRequest> Requests { get; } = [];

        public Task SubmitAsync(SignatureRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Requests.Count == 1 ? throw new HttpRequestException("Simulated timeout") : Task.CompletedTask;
        }
    }
}
