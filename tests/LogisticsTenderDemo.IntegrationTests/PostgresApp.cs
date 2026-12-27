using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace LogisticsTenderDemo.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresApp>
{
    public const string Name = "postgres";
}

/// <summary>
/// The real app on a throwaway PostgreSQL container with the same image as Compose and Kubernetes.
/// Needs a local Docker engine. Testcontainers removes the container afterwards, also after a crash.
/// </summary>
public class PostgresApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Password = "test-only-password";
    public static readonly Actor Buyer = DemoAccounts.All[0];
    public static readonly Actor Alpha = DemoAccounts.All[1];
    public static readonly Actor Beta = DemoAccounts.All[2];

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17.12").Build();

    public IDbContextFactory<AppDbContext> Db => Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

    public virtual async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await _postgres.StartAsync(timeout.Token);
        await using var db = await Db.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:Default", _postgres.GetConnectionString());
        builder.UseSetting("DemoAuth:Password", Password);
    }

    async Task IAsyncLifetime.DisposeAsync() => await DisposeAsync();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Creates a service with the app's own dependencies, except for the ones given here.</summary>
    public T Create<T>(params object[] overrides) => ActivatorUtilities.CreateInstance<T>(Services, overrides);

    /// <summary>Contexts for the same database whose saves and commits the test can observe or delay.</summary>
    public IDbContextFactory<AppDbContext> DbWith(IInterceptor interceptor) => new InterceptedDbFactory(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_postgres.GetConnectionString()).AddInterceptors(interceptor).Options);

    /// <summary>Runs one operation in its own DI scope, like a separate user.</summary>
    public async Task<T> Async<TService, T>(Func<TService, Task<T>> use) where TService : notnull
    {
        await using var scope = Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public Task Async<TService>(Func<TService, Task> use) where TService : notnull =>
        Async<TService, bool>(async s => { await use(s); return true; });

    public async Task<Guid> OpenTenderAsync()
    {
        var id = await Async<TenderService, Guid>(s => s.CreateAsync(Buyer, new TenderInput
        {
            Title = "Integration test",
            Origin = "Porto",
            Destination = "Ghent",
            DeadlineUtc = DateTime.UtcNow.AddDays(3)
        }, default));
        await Async<TenderService>(s => s.OpenAsync(Buyer, id, default));
        return id;
    }

    public Task<Guid> SubmitAsync(Actor actor, Guid tenderId, decimal price, int days) =>
        Async<IOfferService, Guid>(s =>
            s.SubmitAsync(actor, tenderId, new OfferInput { PriceEur = price, DeliveryDays = days }, default));

    public async Task<Guid> PendingContractAsync()
    {
        var tenderId = await OpenTenderAsync();
        var offerId = await SubmitAsync(Alpha, tenderId, 100m, 2);
        await Async<IOfferService>(s => s.AwardAsync(Buyer, offerId, default));
        var id = await Async<ContractService, Guid>(s => s.CreateDraftAsync(Buyer, tenderId, default));
        await Async<ContractService>(s => s.ApproveAsync(Buyer, id, default));
        await Async<ContractService>(s => s.StartSignatureAsync(Buyer, id, default));
        return id;
    }

    private sealed class InterceptedDbFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
