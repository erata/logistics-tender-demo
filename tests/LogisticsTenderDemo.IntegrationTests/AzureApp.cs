using Microsoft.AspNetCore.Hosting;
using Testcontainers.Azurite;
using Testcontainers.ServiceBus;

namespace LogisticsTenderDemo.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class AzureCollection : ICollectionFixture<AzureApp>
{
    public const string Name = "azure";
}

/// <summary>
/// The app with Azure Blob Storage on Azurite, the image used by compose.azure.yaml. The archive worker is off,
/// so the tests decide when archiving runs. Service Bus is tested separately in <see cref="ServiceBusApp"/>.
/// </summary>
public class AzureApp : PostgresApp
{
    private readonly AzuriteContainer _azurite =
        new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:3.38.0").Build();

    public string BlobConnectionString => _azurite.GetConnectionString();

    public override async Task InitializeAsync()
    {
        await _azurite.StartAsync();
        await base.InitializeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Azure:Blob:ConnectionString", _azurite.GetConnectionString());
        builder.UseSetting("Azure:Blob:ArchiveWorkerEnabled", "false");
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _azurite.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

[CollectionDefinition(Name)]
public sealed class ServiceBusCollection : ICollectionFixture<ServiceBusApp>
{
    public const string Name = "servicebus";
}

/// <summary>
/// The app with the Azure Service Bus emulator and its SQL Server. Both images require license acceptance, so the
/// tests run only when SERVICEBUS_EMULATOR_ACCEPT_EULA=Y is set by the person or pipeline that accepts the terms
/// listed in docs/azure.md. Without it, nothing is started and the tests are skipped.
/// </summary>
public class ServiceBusApp : PostgresApp
{
    public const string Queue = "signature-events";

    public static bool LicenseAccepted =>
        Environment.GetEnvironmentVariable("SERVICEBUS_EMULATOR_ACCEPT_EULA") == "Y";

    private readonly ServiceBusContainer? _serviceBus = LicenseAccepted
        ? new ServiceBusBuilder("mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1")
            .WithAcceptLicenseAgreement(true)
            .WithConfig(Path.Combine(AppContext.BaseDirectory, "servicebus-config.json"))
            .Build()
        : null;

    public string ConnectionString => _serviceBus!.GetConnectionString();

    public override async Task InitializeAsync()
    {
        if (_serviceBus is null)
            return;
        await _serviceBus.StartAsync();
        await base.InitializeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Azure:ServiceBus:ConnectionString", _serviceBus!.GetConnectionString());
    }

    public override async ValueTask DisposeAsync()
    {
        if (_serviceBus is null)
            return;
        await base.DisposeAsync();
        await _serviceBus.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A test that needs the Service Bus emulator. Skipped unless its license was accepted.</summary>
public sealed class ServiceBusFactAttribute : FactAttribute
{
    public ServiceBusFactAttribute()
    {
        if (!ServiceBusApp.LicenseAccepted)
            Skip = "Set SERVICEBUS_EMULATOR_ACCEPT_EULA=Y after reading the license terms in docs/azure.md.";
    }
}
