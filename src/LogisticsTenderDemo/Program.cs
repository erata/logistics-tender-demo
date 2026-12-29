using System.Diagnostics;
using System.Text.Json.Serialization;
using LogisticsTenderDemo.Api;
using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Components;
using LogisticsTenderDemo.Core;
using LogisticsTenderDemo.Data;
using LogisticsTenderDemo.Integrations;
using LogisticsTenderDemo.Observability;
using LogisticsTenderDemo.Operations;
using LogisticsTenderDemo.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// Every log line written during a request carries its TraceId, the same value as X-Correlation-ID below.
builder.Logging.Configure(o => o.ActivityTrackingOptions = ActivityTrackingOptions.TraceId);

// Traces, metrics and logs with OpenTelemetry. Exported only when OTEL_EXPORTER_OTLP_ENDPOINT is set.
// One-shot commands such as the container health probe run every few seconds and would only add noise.
if (!Commands.IsCommand(args))
    builder.AddAppTelemetry();

// A factory, not a scoped DbContext: an Interactive Server scope lives as long as the circuit (maybe hours),
// and a DbContext is neither thread-safe nor meant to live that long. Services create one per operation.
builder.Services.AddDbContextFactory<AppDbContext>((services, options) =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Default");
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException("ConnectionStrings:Default is missing. See docs/deployment.md.");
    // Npgsql tries Kerberos encryption by default. The demo has no Kerberos, and the slim runtime image has no
    // Kerberos library, which would print a misleading error on every start.
    options.UseNpgsql(new NpgsqlConnectionStringBuilder(connectionString)
    {
        GssEncryptionMode = GssEncryptionMode.Disable
    }.ConnectionString);
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TenderChangeNotifier>();
builder.Services.AddSingleton<WorkflowMetrics>();
builder.Services.AddHostedService<WorkflowMetricsInitializer>();
builder.Services.AddSingleton<ISignatureProvider, FakeSignatureProvider>();
builder.Services.AddScoped<TenderService>();
builder.Services.AddScoped<IOfferService, OfferService>();
builder.Services.AddScoped<ContractService>();

// Optional Azure Blob Storage archive and Azure Service Bus queue, locally on Azurite and the Service Bus emulator.
// The one-shot commands (migrate, smoke) use the direct path, so they work without these services.
if (Commands.IsCommand(args))
    builder.Services.AddSingleton(AzureIntegrationStatus.None);
else
    builder.AddAzureIntegrations();

var login = LoginMode.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(login);
var authOptions = builder.Services.AddOptions<DemoAuthOptions>().BindConfiguration("DemoAuth");
if (!login.UseKeycloak && !Commands.IsCommand(args))
{
    authOptions.Validate(o => o.Password.Length >= DemoAuthOptions.MinPasswordLength,
            $"DemoAuth:Password is missing or shorter than {DemoAuthOptions.MinPasswordLength} characters. See docs/deployment.md.")
        .ValidateOnStart();
}

builder.Services.AddDataProtection()
    .SetApplicationName("logistics-tender-demo")
    .PersistKeysToDbContext<AppDbContext>();

// Separate schemes also isolate the protected tickets when switching login modes.
var cookieScheme = login.UseKeycloak ? "KeycloakSession" : CookieAuthenticationDefaults.AuthenticationScheme;
var authentication = builder.Services.AddAuthentication(cookieScheme)
    .AddCookie(cookieScheme, options =>
    {
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/login";
        options.Cookie.Name = login.UseKeycloak ? "logistics-keycloak-auth" : "logistics-demo-auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        // Local HTTP only. Behind HTTPS this must be CookieSecurePolicy.Always.
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
    });
if (login.UseKeycloak && !Commands.IsCommand(args))
    authentication.AddKeycloakLogin(builder.Configuration, cookieScheme);
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddCheck<DatabaseReadyCheck>("database", tags: ["ready"]);

var app = builder.Build();

if (Commands.IsCommand(args))
    return await Commands.RunAsync(args, app.Services, app.Lifetime.ApplicationStopping);

app.Use(async (context, next) =>
{
    // OnStarting, because the exception handler clears headers that were set earlier.
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Correlation-ID"] = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
        return Task.CompletedTask;
    });
    await next();
});

app.UseExceptionHandler("/error", createScopeForErrors: true);
app.UseStatusCodePages(); // Gives empty 4xx responses a body: ProblemDetails for API clients, plain text otherwise.
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Live: "the process responds". It must not check the database, or an outage would restart healthy pods.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

if (app.Environment.IsDevelopment())
    app.MapOpenApi(); // /openapi/v1.json

app.MapTenderApi();

if (login.UseKeycloak)
{
    app.MapGet("/auth/keycloak", (string? returnUrl) =>
        Results.Challenge(new AuthenticationProperties
        {
            RedirectUri = Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult.IsLocalUrl(returnUrl)
                ? returnUrl : "/"
        }, [OpenIdConnectDefaults.AuthenticationScheme])).ExcludeFromDescription();
}

app.MapPost("/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await antiforgery.IsRequestValidAsync(context))
        return Results.BadRequest();
    await context.SignOutAsync();
    if (login.UseKeycloak)
        return Results.SignOut(new AuthenticationProperties { RedirectUri = "/login" },
            [OpenIdConnectDefaults.AuthenticationScheme]);
    return Results.LocalRedirect("/login");
}).ExcludeFromDescription();

app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

await app.RunAsync();
return 0;

/// <summary>Visible to WebApplicationFactory in the integration tests.</summary>
public partial class Program;
