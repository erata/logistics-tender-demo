using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using LogisticsTenderDemo.Services;

namespace LogisticsTenderDemo.Integrations;

/// <summary>Which optional Azure integrations this instance uses. The contract page shows it.</summary>
public sealed record AzureIntegrationStatus(bool ArchiveEnabled, bool SignatureQueueEnabled)
{
    public static readonly AzureIntegrationStatus None = new(false, false);
}

/// <summary>
/// Registers Azure Blob Storage (contract archive) and Azure Service Bus (signature events) when they are
/// configured. Each one accepts either a connection string, used locally for Azurite and the Service Bus
/// emulator, or an endpoint, used in Azure with a managed identity through DefaultAzureCredential. The code
/// is the same in both cases. Nothing is registered when a section is missing. See docs/azure.md.
/// </summary>
public static class AzureIntegrations
{
    public const string BlobSection = "Azure:Blob";
    public const string ServiceBusSection = "Azure:ServiceBus";

    public static WebApplicationBuilder AddAzureIntegrations(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var services = builder.Services;

        // One credential for both clients. In Azure it finds the managed identity, with AZURE_CLIENT_ID selecting a
        // user-assigned one. Locally it would find "az login", but the local setup uses connection strings instead.
        var credential = new Lazy<TokenCredential>(() => new DefaultAzureCredential());

        var blob = configuration.GetSection(BlobSection);
        var blobClient = CreateBlobClient(blob, credential);
        if (blobClient is not null)
        {
            services.AddSingleton(blobClient);
            services.AddSingleton<IContractArchive>(sp => new BlobContractArchive(
                sp.GetRequiredService<BlobServiceClient>(), blob["Container"] ?? BlobContractArchive.DefaultContainer));
            services.AddScoped<ContractArchiveService>();
            // On by default. Off for tests that run the archive service themselves.
            if (blob.GetValue("ArchiveWorkerEnabled", true))
                services.AddHostedService<ContractArchiveWorker>();
        }

        var bus = configuration.GetSection(ServiceBusSection);
        var busClient = CreateServiceBusClient(bus, credential);
        if (busClient is not null)
        {
            var queue = bus["SignatureEventsQueue"] ?? SignatureEventQueue.DefaultQueue;
            services.AddSingleton(busClient);
            services.AddSingleton(sp => new SignatureEventQueue(sp.GetRequiredService<ServiceBusClient>(), queue));
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<SignatureEventConsumer>(sp, queue));
        }

        services.AddSingleton(new AzureIntegrationStatus(blobClient is not null, busClient is not null));
        return builder;
    }

    private static BlobServiceClient? CreateBlobClient(IConfigurationSection section, Lazy<TokenCredential> credential)
    {
        if (section["ConnectionString"] is { Length: > 0 } connectionString)
            return new BlobServiceClient(connectionString);
        if (section["ServiceUri"] is { Length: > 0 } serviceUri)
            return new BlobServiceClient(new Uri(serviceUri), credential.Value);
        return null;
    }

    private static ServiceBusClient? CreateServiceBusClient(IConfigurationSection section, Lazy<TokenCredential> credential)
    {
        if (section["ConnectionString"] is { Length: > 0 } connectionString)
            return new ServiceBusClient(connectionString);
        if (section["FullyQualifiedNamespace"] is { Length: > 0 } fullyQualifiedNamespace)
            return new ServiceBusClient(fullyQualifiedNamespace, credential.Value);
        return null;
    }
}
