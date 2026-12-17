using LogisticsTenderDemo.Data;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Operations;

/// <summary>
/// One-shot commands in the same binary and image as the web app:
/// "migrate" (Compose service and Kubernetes Job), "healthcheck" (container probe) and "smoke" (demo check).
/// </summary>
public static class Commands
{
    public static bool IsCommand(string[] args) => args is ["migrate" or "healthcheck" or "smoke", ..];

    public static async Task<int> RunAsync(string[] args, IServiceProvider services, CancellationToken ct)
    {
        if (args[0] == "healthcheck")
            return await HealthCheckAsync(ct);

        await using var scope = services.CreateAsyncScope();
        try
        {
            if (args[0] == "migrate")
                await MigrateAsync(scope.ServiceProvider, ct);
            else
                await SmokeCheck.RunAsync(args[1..], scope.ServiceProvider, ct);
            return 0;
        }
        catch (Exception ex)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Command")
                .LogCritical(ex, "Command {Command} failed", args[0]);
            return 1;
        }
    }

    private static async Task MigrateAsync(IServiceProvider services, CancellationToken ct)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Migration");
        await using var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(ct);

        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        logger.LogInformation("Applying {Count} pending migration(s)", pending.Count);
        await db.Database.MigrateAsync(ct); // EF Core takes a database-wide lock, so parallel runs are safe.

        if (services.GetRequiredService<IConfiguration>().GetValue<bool>("Demo:Seed"))
        {
            await DemoData.SeedAsync(db, ct);
            logger.LogInformation("Demo data is present");
        }
    }

    // The ASP.NET runtime image has no curl or wget, so the app checks itself.
    private static async Task<int> HealthCheckAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        try
        {
            using var response = await http.GetAsync("http://localhost:8080/health/ready", ct);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return 1;
        }
    }
}
