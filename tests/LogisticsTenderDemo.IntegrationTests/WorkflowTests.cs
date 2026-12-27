using System.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Services;
using Microsoft.EntityFrameworkCore;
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
    public async Task Unexpected_unique_violation_is_not_disguised_as_a_conflict()
    {
        var tenderId = await app.OpenTenderAsync();
        var now = DateTimeOffset.UtcNow;
        await using var db = await app.Db.CreateDbContextAsync();
        db.Add(Tender.Create(tenderId, "Same primary key", "A", "B", now.AddDays(1), now));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveOrConflictAsync("conflict", default));

        Assert.Equal("PK_Tenders", Assert.IsType<PostgresException>(ex.InnerException).ConstraintName);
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
        var service = app.Create<ContractService>(provider);
        var id = await app.PendingContractAsync();
        await app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, id, SignatureOutcome.Failed, default));

        var failure = await Assert.ThrowsAsync<ProviderUnavailableException>(
            () => service.StartSignatureAsync(Buyer, id, default));
        Assert.IsType<HttpRequestException>(failure.InnerException);
        Assert.Equal(ContractStatus.SignaturePending, (await GetAsync(id)).Status);

        await service.ResubmitSignatureAsync(Buyer, id, default);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(provider.Requests[0], provider.Requests[1]); // Same request ID and idempotency key.
    }

    [Fact]
    public async Task Award_and_duplicate_event_are_counted()
    {
        var counts = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == WorkflowMetrics.MeterName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            counts.AddOrUpdate(NameWithTags(instrument, tags), value, (_, sum) => sum + value));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            counts.AddOrUpdate(NameWithTags(instrument, tags), 1, (_, sum) => sum + 1));
        listener.Start();

        var id = await app.PendingContractAsync(); // One offer, one award.
        await app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, id, SignatureOutcome.Completed, default));
        await app.Async<ContractService>(s => s.ReplayLastEventAsync(Buyer, id, default));

        Assert.Equal(1, counts["logistics.offers.submitted"]);
        Assert.Equal(1, counts["logistics.tenders.awarded"]);
        Assert.Equal(1, counts["logistics.signature.duplicate_events"]);
        Assert.Equal(1, counts["logistics.signature.events[signature.outcome=Completed]"]);
        Assert.Equal(1, counts["logistics.signature.request.duration[signature.result=sent]"]);
        Assert.False(counts.ContainsKey("logistics.tenders.award_conflicts"));
    }

    [Fact]
    public async Task Workflow_steps_are_traced_with_their_ids()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == WorkflowMetrics.MeterName,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        var id = await app.PendingContractAsync();
        await app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, id, SignatureOutcome.Completed, default));
        await app.Async<ContractService>(s => s.ReplayLastEventAsync(Buyer, id, default));

        // Other tests in the collection may run their own workflow, so look only at this contract's spans.
        var send = Assert.Single(spans, a => a.OperationName == "signature.send" && Equals(a.GetTagItem("contract.id"), id));
        var events = spans.Where(a => a.OperationName == "signature.event"
            && Equals(a.GetTagItem("signature.request_id"), send.GetTagItem("signature.request_id"))).ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal(true, events[1].GetTagItem("signature.duplicate"));
        Assert.Contains(spans, a => a.OperationName == "tender.award" && a.Status != ActivityStatusCode.Error);
        Assert.Contains(spans, a => a.OperationName == "offer.submit" && a.GetTagItem("offer.id") is Guid);
    }

    private static string NameWithTags(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
        tags.IsEmpty ? instrument.Name
            : $"{instrument.Name}[{string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))}]";

    private Task<ContractDto> GetAsync(Guid id) =>
        app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default));

    private Task<SignatureEventResult> HandleAsync(SignatureEvent e) =>
        app.Async<ContractService, SignatureEventResult>(s => s.HandleSignatureEventAsync(e, default));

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
