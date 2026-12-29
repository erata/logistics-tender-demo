using System.Diagnostics;
using System.Text.Json;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Integrations;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Services;

/// <summary>What the archive keeps for a signed contract: the agreed terms and the full status history.</summary>
public sealed record ContractArchiveDocument(
    int SchemaVersion, Guid ContractId, Guid TenderId, string TenderTitle, string Origin, string Destination,
    string CarrierName, decimal PriceEur, int DeliveryDays, string SignatureRequestId, int SignatureAttempt,
    DateTimeOffset ArchivedAtUtc, IReadOnlyList<AuditDto> History, string Notice);

/// <summary>
/// Copies signed contracts to the archive. Signing does not wait for the archive: a background worker picks up
/// every signed contract without an archive copy, so an archive outage delays the copy but never loses it.
/// </summary>
public sealed class ContractArchiveService(
    IDbContextFactory<AppDbContext> dbFactory,
    IContractArchive archive,
    TimeProvider clock,
    TenderChangeNotifier notifier,
    WorkflowMetrics metrics,
    ILogger<ContractArchiveService> logger)
{
    private const int BatchSize = 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Archives up to one batch of waiting contracts. Returns how many were archived.</summary>
    public async Task<int> ArchivePendingAsync(CancellationToken ct)
    {
        List<Guid> waiting;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            waiting = await db.Contracts.AsNoTracking()
                .Where(c => c.Status == ContractStatus.Signed && c.ArchiveName == null)
                .OrderBy(c => c.CreatedAtUtc).Select(c => c.Id).Take(BatchSize).ToListAsync(ct);
        }

        var archived = 0;
        foreach (var id in waiting)
        {
            try
            {
                if (await ArchiveAsync(id, ct))
                    archived++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The next run tries again. One broken contract must not block the others.
                logger.LogWarning(ex, "Contract {ContractId} could not be archived", id);
                metrics.ArchiveFailures.Add(1);
            }
        }
        return archived;
    }

    /// <summary>Opens the archive copy if the actor may see the contract and a copy exists.</summary>
    public async Task<Stream?> OpenAsync(Actor actor, Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var name = await db.ContractsVisibleTo(actor).Where(c => c.Id == id).Select(c => c.ArchiveName).SingleOrDefaultAsync(ct);
        return name is null ? null : await archive.OpenReadAsync(name, ct);
    }

    private async Task<bool> ArchiveAsync(Guid id, CancellationToken ct)
    {
        using var activity = WorkflowMetrics.StartActivity("contract.archive");
        activity?.SetTag("contract.id", id);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var contract = await db.Contracts.SingleAsync(c => c.Id == id, ct);
        if (contract.ArchiveName is not null)
            return false; // Another instance was faster.

        var name = archive.NameFor(id);
        var now = clock.GetUtcNow();
        try
        {
            await archive.StoreAsync(name, BinaryData.FromObjectAsJson(await BuildDocumentAsync(db, contract, now, ct), Json), ct);

            // Written after the upload: a crash in between repeats the upload, which keeps the first copy.
            contract.RecordArchive(name, now);
            await db.SaveOrConflictAsync("The contract was archived at the same time.", ct);
        }
        catch (Exception) when (activity is not null)
        {
            activity.SetStatus(ActivityStatusCode.Error, "Archive failed");
            throw;
        }

        activity?.SetTag("archive.name", name);
        metrics.ContractsArchived.Add(1);
        logger.LogInformation("Contract {ContractId} archived as {ArchiveName}", id, name);
        notifier.Publish(contract.TenderId);
        return true;
    }

    private static async Task<ContractArchiveDocument> BuildDocumentAsync(
        AppDbContext db, Contract contract, DateTimeOffset now, CancellationToken ct)
    {
        var terms = await (
            from t in db.Tenders
            join o in db.Offers on t.Id equals o.TenderId
            where t.Id == contract.TenderId && o.Id == contract.OfferId
            select new { t.Title, t.Origin, t.Destination, o.CarrierName, o.PriceEur, o.DeliveryDays }).SingleAsync(ct);
        var history = await db.AuditEntries.AsNoTracking()
            .Where(a => a.EntityType == nameof(Contract) && a.EntityId == contract.Id)
            .OrderBy(a => a.Id)
            .Select(a => new AuditDto(a.Id, a.FromStatus, a.ToStatus, a.Actor, a.AtUtc))
            .ToListAsync(ct);

        return new ContractArchiveDocument(
            SchemaVersion: 1, contract.Id, contract.TenderId, terms.Title, terms.Origin, terms.Destination,
            terms.CarrierName, terms.PriceEur, terms.DeliveryDays, contract.SignatureRequestId!, contract.SignatureAttempt,
            now, history,
            Notice: "Fictional demo data. The signature was simulated and has no legal effect.");
    }
}

/// <summary>
/// Runs <see cref="ContractArchiveService.ArchivePendingAsync"/> shortly after a change and otherwise on a timer,
/// which also picks up contracts left over from an archive outage or a restart.
/// </summary>
public sealed class ContractArchiveWorker(
    IServiceScopeFactory scopes,
    TenderChangeNotifier notifier,
    IConfiguration configuration,
    ILogger<ContractArchiveWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim _wakeUp = new(0, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue("Azure:Blob:ArchiveInterval", TimeSpan.FromSeconds(30));
        notifier.Changed += OnChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<ContractArchiveService>().ArchivePendingAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Archive run failed. Next attempt in {Interval}.", interval);
                }
                await _wakeUp.WaitAsync(interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            notifier.Changed -= OnChanged;
        }
    }

    /// <summary>A signed contract publishes a change. Wake up at most once, however many changes arrive.</summary>
    private void OnChanged(Guid tenderId)
    {
        if (_wakeUp.CurrentCount == 0)
        {
            try { _wakeUp.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    public override void Dispose()
    {
        _wakeUp.Dispose();
        base.Dispose();
    }
}
