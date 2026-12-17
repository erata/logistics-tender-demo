using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using LogisticsTenderDemo.Core;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace LogisticsTenderDemo.Auth;

public sealed class DemoAuthOptions
{
    public const int MinPasswordLength = 12;

    /// <summary>One locally generated password for all demo accounts. Never stored in the repository.</summary>
    public string Password { get; set; } = "";
}

/// <summary>
/// LOCAL DEMO ONLY. Three fixed accounts with one shared password from local configuration. There is no
/// user store, lockout or password reset. A real system would use an identity provider or ASP.NET Core Identity.
/// </summary>
public static class DemoAccounts
{
    public const string AlphaCarrier = "Alpha Freight (fictional)";
    public const string BetaCarrier = "Beta Cargo (fictional)";
    private const string CarrierClaim = "carrier_name";

    public static IReadOnlyList<Actor> All { get; } =
    [
        new("buyer", Roles.Buyer, null),
        new("carrier-alpha", Roles.Carrier, AlphaCarrier),
        new("carrier-beta", Roles.Carrier, BetaCarrier)
    ];

    public static ClaimsPrincipal? SignIn(string? userName, string? password, DemoAuthOptions options)
    {
        // Hash first: FixedTimeEquals needs equal lengths, and the comparison time then reveals nothing.
        var passwordOk = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(password ?? "")),
            SHA256.HashData(Encoding.UTF8.GetBytes(options.Password)));
        var account = All.SingleOrDefault(a => a.UserName == userName);
        return passwordOk && account is not null ? ToPrincipal(account) : null;
    }

    public static ClaimsPrincipal ToPrincipal(Actor actor)
    {
        List<Claim> claims = [new(ClaimTypes.Name, actor.UserName), new(ClaimTypes.Role, actor.Role)];
        if (actor.CarrierName is not null)
            claims.Add(new Claim(CarrierClaim, actor.CarrierName));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public static Actor ToActor(this ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true, Name: { } name }
            ? new Actor(name, user.FindFirstValue(ClaimTypes.Role) ?? "", user.FindFirstValue(CarrierClaim))
            : throw new ForbiddenException("Sign in first.");
}
