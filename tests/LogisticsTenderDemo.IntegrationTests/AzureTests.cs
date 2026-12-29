using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Integrations;
using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LogisticsTenderDemo.IntegrationTests.PostgresApp;

namespace LogisticsTenderDemo.IntegrationTests;

[Collection(AzureCollection.Name)]
public partial class ArchiveTests(AzureApp app)
{
    [Fact]
    public async Task Signed_contract_is_archived_once_and_only_its_parties_can_read_it()
    {
        var id = await SignedContractAsync();

        Assert.True(await ArchiveAsync() >= 1);
        var contract = await app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default));
        Assert.Equal($"contracts/{id:D}.json", contract.ArchiveName);
        Assert.NotNull(contract.ArchivedAtUtc);

        // A second run finds nothing to do for this contract.
        await ArchiveAsync();
        Assert.Equal(contract.ArchivedAtUtc, (await app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default))).ArchivedAtUtc);

        using var buyer = await SignInAsync(Buyer);
        var document = await buyer.GetFromJsonAsync<ContractArchiveDocument>($"/api/contracts/{id}/archive");
        Assert.Equal(id, document!.ContractId);
        Assert.Equal(["Draft", "Approved", "SignaturePending", "Signed"], document.History.Select(h => h.ToStatus));

        using var alpha = await SignInAsync(Alpha);
        Assert.Equal(HttpStatusCode.OK, (await alpha.GetAsync($"/api/contracts/{id}/archive")).StatusCode);
        using var beta = await SignInAsync(Beta);
        Assert.Equal(HttpStatusCode.NotFound, (await beta.GetAsync($"/api/contracts/{id}/archive")).StatusCode);
        using var anonymous = NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/contracts/{id}/archive")).StatusCode);
    }

    [Fact]
    public async Task Archive_copy_is_never_overwritten()
    {
        var archive = app.Services.GetRequiredService<IContractArchive>();
        var name = archive.NameFor(Guid.NewGuid());

        await archive.StoreAsync(name, BinaryData.FromString("""{"copy":1}"""), default);
        await archive.StoreAsync(name, BinaryData.FromString("""{"copy":2}"""), default);

        await using var stored = (await archive.OpenReadAsync(name, default))!;
        using var reader = new StreamReader(stored);
        Assert.Equal("""{"copy":1}""", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Archive_outage_delays_the_copy_but_does_not_lose_it()
    {
        var id = await SignedContractAsync();

        var failing = app.Create<ContractArchiveService>(new UnavailableArchive());
        await failing.ArchivePendingAsync(default);
        Assert.Null((await app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default))).ArchiveName);

        await ArchiveAsync();
        Assert.NotNull((await app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default))).ArchiveName);
        var blobs = new BlobServiceClient(app.BlobConnectionString).GetBlobContainerClient(BlobContractArchive.DefaultContainer);
        Assert.True(await blobs.GetBlobClient($"contracts/{id:D}.json").ExistsAsync());
    }

    [Fact]
    public async Task Worker_archives_soon_after_the_signature()
    {
        var worker = ActivatorUtilities.CreateInstance<ContractArchiveWorker>(app.Services);
        await worker.StartAsync(default);
        try
        {
            var id = await SignedContractAsync();
            await Eventually(async () =>
                (await app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default))).ArchiveName is not null);
        }
        finally
        {
            await worker.StopAsync(default);
            worker.Dispose();
        }
    }

    private async Task<Guid> SignedContractAsync()
    {
        var id = await app.PendingContractAsync();
        await app.Async<ContractService>(s => s.SimulateResultAsync(Buyer, id, SignatureOutcome.Completed, default));
        return id;
    }

    private Task<int> ArchiveAsync() => app.Async<ContractArchiveService, int>(s => s.ArchivePendingAsync(default));

    private HttpClient NewClient() => app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private async Task<HttpClient> SignInAsync(Actor actor)
    {
        var client = NewClient();
        var token = Token().Match(await client.GetStringAsync("/login")).Groups[1].Value;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = token,
            ["Input.UserName"] = actor.UserName,
            ["Input.Password"] = Password
        });
        using var response = await client.PostAsync("/login", form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    internal static async Task Eventually(Func<Task<bool>> condition, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, $"The condition was not met within {seconds} seconds.");
            await Task.Delay(200);
        }
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex Token();

    private sealed class UnavailableArchive : IContractArchive
    {
        public string NameFor(Guid contractId) => $"contracts/{contractId:D}.json";
        public Task StoreAsync(string name, BinaryData document, CancellationToken ct) =>
            throw new HttpRequestException("Simulated storage outage");
        public Task<Stream?> OpenReadAsync(string name, CancellationToken ct) => Task.FromResult<Stream?>(null);
    }
}

[Collection(ServiceBusCollection.Name)]
public class ServiceBusTests(ServiceBusApp app)
{
    [ServiceBusFact]
    public async Task Event_delivered_twice_through_the_queue_is_applied_once()
    {
        var results = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "logistics.signature.queue.messages")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            results.AddOrUpdate(tags[0].Value!.ToString()!, value, (_, sum) => sum + value));
        listener.Start();

        var id = await app.PendingContractAsync();
        Assert.Equal(SignatureEventResult.Queued, await app.Async<ContractService, SignatureEventResult>(
            s => s.SimulateResultAsync(Buyer, id, SignatureOutcome.Completed, default)));
        await ArchiveTests.Eventually(async () => (await GetAsync(id)).Status == ContractStatus.Signed);

        Assert.Equal(SignatureEventResult.Queued, await app.Async<ContractService, SignatureEventResult>(
            s => s.ReplayLastEventAsync(Buyer, id, default)));
        await ArchiveTests.Eventually(() => Task.FromResult(results.GetValueOrDefault("duplicate") >= 1));

        await using var db = await app.Db.CreateDbContextAsync();
        Assert.Equal(1, await db.ProcessedSignatureEvents.CountAsync(p => p.ContractId == id));
        Assert.Equal(4, await db.AuditEntries.CountAsync(a => a.EntityId == id));
    }

    [ServiceBusFact]
    public async Task Event_without_a_matching_request_goes_to_the_dead_letter_queue()
    {
        var queue = app.Services.GetRequiredService<SignatureEventQueue>();
        var eventId = $"evt-{Guid.NewGuid():N}";
        await queue.SendAsync(new SignatureEvent(eventId, "req-does-not-exist", SignatureOutcome.Completed), default);

        await using var client = new ServiceBusClient(app.ConnectionString);
        await using var deadLetters = client.CreateReceiver(ServiceBusApp.Queue,
            new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        ServiceBusReceivedMessage? message = null;
        await ArchiveTests.Eventually(async () =>
        {
            message = await deadLetters.ReceiveMessageAsync(TimeSpan.FromSeconds(1));
            if (message is not null && message.MessageId != eventId)
            {
                await deadLetters.CompleteMessageAsync(message);
                message = null;
            }
            return message is not null;
        }, seconds: 30);

        Assert.Equal("RuleViolation", message!.DeadLetterReason);
        await deadLetters.CompleteMessageAsync(message);
    }

    private Task<ContractDto> GetAsync(Guid id) =>
        app.Async<ContractService, ContractDto>(s => s.GetAsync(Buyer, id, default));
}
