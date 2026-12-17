using System.Data.Common;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using static LogisticsTenderDemo.IntegrationTests.PostgresApp;

namespace LogisticsTenderDemo.IntegrationTests;

/// <summary>
/// Forces the critical interleavings instead of hoping for them. <see cref="BeforeSave"/> stops an operation
/// after it has read its data and before it writes, and <see cref="WaitForBlockedSessionsAsync"/> asks
/// PostgreSQL which sessions wait for a lock. Timeouts only limit how long a broken test can hang.
/// </summary>
[Collection(PostgresCollection.Name)]
public class ConcurrencyTests(PostgresApp app)
{
    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_awards_based_on_the_same_state_produce_one_winner_and_one_conflict(bool sameOffer)
    {
        var tenderId = await app.OpenTenderAsync();
        var first = await app.SubmitAsync(Alpha, tenderId, 100m, 2);
        var second = sameOffer ? first : await app.SubmitAsync(Beta, tenderId, 90m, 3);
        var db = app.DbWith(new BeforeSave(AllArrived(2)));

        Guid[] offers = [first, second];
        var results = await Task.WhenAll(offers.Select(id => Record.ExceptionAsync(() =>
            app.Create<OfferService>(db).AwardAsync(Buyer, id, default)))).WaitAsync(SafetyTimeout);

        Assert.Single(results, r => r is null);
        Assert.IsType<ConflictException>(Assert.Single(results, r => r is not null));
        var awarded = offers[Array.IndexOf(results, null)];
        await using var check = await app.Db.CreateDbContextAsync();
        Assert.Equal(awarded, (await check.Offers.SingleAsync(o => o.TenderId == tenderId && o.IsWinner)).Id);
        Assert.Equal(["Draft", "Open", "Awarded"], await TenderHistoryAsync(tenderId));
        Assert.Equal(TenderStatus.Awarded, (await check.Tenders.SingleAsync(t => t.Id == tenderId)).Status);
    }

    [Fact]
    public async Task Award_that_loses_against_closing_does_not_claim_that_another_offer_won()
    {
        var tenderId = await app.OpenTenderAsync();
        var offerId = await app.SubmitAsync(Alpha, tenderId, 100m, 2);
        var db = app.DbWith(new BeforeSave(() => app.Async<TenderService>(s => s.CloseAsync(Buyer, tenderId, default))));

        var conflict = await Assert.ThrowsAsync<ConflictException>(() =>
            app.Create<OfferService>(db).AwardAsync(Buyer, offerId, default));

        Assert.DoesNotContain("winner", conflict.Message);
        Assert.Equal(["Draft", "Open", "Closed"], await TenderHistoryAsync(tenderId));
        await app.Async<IOfferService>(s => s.AwardAsync(Buyer, offerId, default)); // Trying again works.
    }

    [Fact]
    public async Task Closing_waits_for_a_running_submission()
    {
        var tenderId = await app.OpenTenderAsync();
        Task? closing = null;
        var db = app.DbWith(new BeforeSave(async () =>
        {
            // The submission has checked the status and holds its row lock. Now somebody closes the tender.
            closing = app.Async<TenderService>(s => s.CloseAsync(Buyer, tenderId, default));
            await WaitForBlockedSessionsAsync(1);
        }));

        var offerId = await app.Create<OfferService>(db).SubmitAsync(Alpha, tenderId, NewOffer(), default);
        await closing!.WaitAsync(SafetyTimeout);

        await using var check = await app.Db.CreateDbContextAsync();
        Assert.Equal(offerId, (await check.Offers.SingleAsync(o => o.TenderId == tenderId)).Id);
        Assert.Equal(["Draft", "Open", "Closed"], await TenderHistoryAsync(tenderId));
    }

    [Fact]
    public async Task Submissions_do_not_block_each_other()
    {
        var tenderId = await app.OpenTenderAsync();
        // Both hold their lock on the tender at the same time. An exclusive lock would never let the second arrive.
        var db = app.DbWith(new BeforeSave(AllArrived(2)));

        await Task.WhenAll(new[] { Alpha, Beta }.Select(carrier =>
            app.Create<OfferService>(db).SubmitAsync(carrier, tenderId, NewOffer(), default))).WaitAsync(SafetyTimeout);

        await using var check = await app.Db.CreateDbContextAsync();
        Assert.Equal(2, await check.Offers.CountAsync(o => o.TenderId == tenderId));
    }

    [Fact]
    public async Task Duplicates_that_arrive_while_the_first_event_is_processed_are_ignored()
    {
        var id = await app.PendingContractAsync();
        var requestId = (await GetContractAsync(id)).SignatureRequestId!;
        var e = new SignatureEvent($"evt-{Guid.NewGuid():N}", requestId, SignatureOutcome.Completed);
        Task<SignatureEventResult>[] duplicates = [];
        var db = app.DbWith(new BeforeSave(async () =>
        {
            duplicates = [.. Enumerable.Range(0, 2).Select(_ =>
                app.Async<ContractService, SignatureEventResult>(s => s.HandleSignatureEventAsync(e, default)))];
            await WaitForBlockedSessionsAsync(2);
        }));

        Assert.Equal(SignatureEventResult.Applied, await app.Create<ContractService>(db).HandleSignatureEventAsync(e, default));
        var results = await Task.WhenAll(duplicates).WaitAsync(SafetyTimeout);

        Assert.All(results, r => Assert.Equal(SignatureEventResult.Duplicate, r));
        Assert.Equal(["Draft", "Approved", "SignaturePending", "Signed"], await ContractHistoryAsync(id));
        await using var check = await app.Db.CreateDbContextAsync();
        Assert.Equal(1, await check.ProcessedSignatureEvents.CountAsync(p => p.ContractId == id));
    }

    [Fact]
    public async Task Two_signature_starts_send_one_request()
    {
        var id = await app.PendingContractAsync();
        await app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, id, SignatureOutcome.Failed, default));
        var provider = new RecordingProvider();
        var db = app.DbWith(new BeforeSave(AllArrived(2)));

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Record.ExceptionAsync(() =>
            app.Create<ContractService>(db, provider).StartSignatureAsync(Buyer, id, default)))).WaitAsync(SafetyTimeout);

        Assert.Single(results, r => r is null);
        Assert.Single(results, r => r is ConflictException);
        Assert.Equal((await GetContractAsync(id)).SignatureRequestId, Assert.Single(provider.Requests).RequestId);
    }

    [Fact]
    public async Task Two_contract_drafts_for_one_tender_end_in_one_contract_and_one_conflict()
    {
        var tenderId = await app.OpenTenderAsync();
        var offerId = await app.SubmitAsync(Alpha, tenderId, 100m, 2);
        await app.Async<IOfferService>(s => s.AwardAsync(Buyer, offerId, default));
        var db = app.DbWith(new BeforeSave(AllArrived(2)));

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Record.ExceptionAsync(() =>
            app.Create<ContractService>(db).CreateDraftAsync(Buyer, tenderId, default)))).WaitAsync(SafetyTimeout);

        Assert.Single(results, r => r is null);
        Assert.Contains("already exists", Assert.Single(results, r => r is ConflictException)!.Message);
        await using var check = await app.Db.CreateDbContextAsync();
        Assert.Equal(1, await check.Contracts.CountAsync(c => c.TenderId == tenderId));
    }

    [Fact]
    public async Task Failed_commit_leaves_no_trace_in_data_or_log()
    {
        var id = await app.PendingContractAsync();
        var requestId = (await GetContractAsync(id)).SignatureRequestId!;
        var log = new ListLogger<ContractService>();
        var service = app.Create<ContractService>(app.DbWith(new FailingCommit()), log);

        await Assert.ThrowsAsync<IOException>(() => service.HandleSignatureEventAsync(
            new SignatureEvent($"evt-{Guid.NewGuid():N}", requestId, SignatureOutcome.Completed), default));

        Assert.Empty(log.Messages); // In particular no "moved to Signed".
        Assert.Equal(["Draft", "Approved", "SignaturePending"], await ContractHistoryAsync(id));
        await using var check = await app.Db.CreateDbContextAsync();
        Assert.False(await check.ProcessedSignatureEvents.AnyAsync(p => p.ContractId == id));
    }

    private static OfferInput NewOffer() => new() { PriceEur = 100m, DeliveryDays = 2 };

    private Task<ContractDto> GetContractAsync(Guid id) =>
        app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default));

    private Task<List<string>> TenderHistoryAsync(Guid id) => HistoryAsync(nameof(Tender), id);

    private Task<List<string>> ContractHistoryAsync(Guid id) => HistoryAsync(nameof(Contract), id);

    private async Task<List<string>> HistoryAsync(string entityType, Guid id)
    {
        await using var db = await app.Db.CreateDbContextAsync();
        return await db.AuditEntries.Where(a => a.EntityType == entityType && a.EntityId == id)
            .OrderBy(a => a.Id).Select(a => a.ToStatus).ToListAsync();
    }

    /// <summary>Returns a step that nobody passes before <paramref name="count"/> operations have reached it.</summary>
    private static Func<Task> AllArrived(int count)
    {
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return () =>
        {
            if (Interlocked.Decrement(ref count) == 0)
                all.SetResult();
            return all.Task.WaitAsync(SafetyTimeout);
        };
    }

    private async Task WaitForBlockedSessionsAsync(int count)
    {
        using var timeout = new CancellationTokenSource(SafetyTimeout);
        await using var db = await app.Db.CreateDbContextAsync(timeout.Token);
        while (await db.Database.SqlQuery<int>($"""
                   SELECT count(*)::int AS "Value" FROM pg_stat_activity
                   WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0
                   """).SingleAsync(timeout.Token) < count)
            await Task.Delay(20, timeout.Token);
    }

    private sealed class BeforeSave(Func<Task> step) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            await step();
            return result;
        }
    }

    private sealed class FailingCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default) =>
            throw new IOException("Simulated connection loss");
    }

    private sealed class RecordingProvider : ISignatureProvider
    {
        public List<SignatureRequest> Requests { get; } = [];

        public Task SubmitAsync(SignatureRequest request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
