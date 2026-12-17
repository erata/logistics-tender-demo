using LogisticsTenderDemo.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace LogisticsTenderDemo.Auth;

public sealed record LoginMode(bool UseKeycloak)
{
    public static LoginMode FromConfiguration(IConfiguration configuration) =>
        configuration["Authentication:Mode"] switch
        {
            null or "Demo" => new(false),
            "OpenIdConnect" => new(true),
            _ => throw new InvalidOperationException("Authentication:Mode must be Demo or OpenIdConnect.")
        };
}

public static class KeycloakLogin
{
    // Only subjects provisioned in the local realm are allowed. A username or a realm-wide
    // role alone must never grant access to a buyer account or another carrier's offers.
    public static Actor? ResolveAccount(string? subject) => subject switch
    {
        "97ff1e37-e383-4262-81cb-d51cb44c06c1" => DemoAccounts.All.Single(a => a.UserName == "buyer"),
        "97ff1e37-e383-4262-81cb-d51cb44c06c2" => DemoAccounts.All.Single(a => a.UserName == "carrier-alpha"),
        "97ff1e37-e383-4262-81cb-d51cb44c06c3" => DemoAccounts.All.Single(a => a.UserName == "carrier-beta"),
        _ => null
    };

    public static void AddKeycloakLogin(this AuthenticationBuilder builder, IConfiguration config, string cookieScheme)
    {
        var secret = config["Authentication:ClientSecret"];
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Keycloak needs Authentication:ClientSecret. See docs/keycloak.md.");

        builder.AddOpenIdConnect(options =>
        {
            options.SignInScheme = cookieScheme;
            options.Authority = "http://localhost:8180/realms/logistics";
            options.ClientId = "logistics-web";
            options.ClientSecret = secret;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.ResponseMode = OpenIdConnectResponseMode.Query;
            options.UsePkce = true;
            options.MapInboundClaims = false;
            // HTTP is restricted to this local demo. Both origins use the same localhost site.
            options.RequireHttpsMetadata = false;
            options.CorrelationCookie.SameSite = options.NonceCookie.SameSite = SameSiteMode.Lax;
            options.CorrelationCookie.SecurePolicy = options.NonceCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Events.OnTokenValidated = context =>
            {
                var account = ResolveAccount(context.Principal?.FindFirst("sub")?.Value);
                if (account is null)
                    context.Fail("Unknown local Keycloak subject.");
                else
                {
                    context.Principal = DemoAccounts.ToPrincipal(account);
                    // Only the ID token is needed as a hint for provider logout.
                    context.Properties!.StoreTokens([new AuthenticationToken
                    {
                        Name = "id_token",
                        Value = context.SecurityToken.RawData
                    }]);
                }
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                context.Response.Redirect("/login?failed=true");
                return Task.CompletedTask;
            };
        });
    }
}
