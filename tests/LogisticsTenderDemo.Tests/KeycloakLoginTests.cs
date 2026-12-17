using LogisticsTenderDemo.Auth;
using Microsoft.Extensions.Configuration;

namespace LogisticsTenderDemo.Tests;

public class KeycloakLoginTests
{
    [Theory]
    [InlineData("97ff1e37-e383-4262-81cb-d51cb44c06c1", "buyer", "Buyer", null)]
    [InlineData("97ff1e37-e383-4262-81cb-d51cb44c06c2", "carrier-alpha", "Carrier", DemoAccounts.AlphaCarrier)]
    [InlineData("97ff1e37-e383-4262-81cb-d51cb44c06c3", "carrier-beta", "Carrier", DemoAccounts.BetaCarrier)]
    public void Subject_grants_only_its_assigned_identity(string subject, string name, string role, string? company)
    {
        var actor = Assert.IsType<Core.Actor>(KeycloakLogin.ResolveAccount(subject));
        Assert.Equal(new Core.Actor(name, role, company), DemoAccounts.ToPrincipal(actor).ToActor());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("buyer")]
    [InlineData("97ff1e37-e383-4262-81cb-d51cb44c06c4")]
    public void Missing_or_unassigned_subject_has_no_access(string? sub) =>
        Assert.Null(KeycloakLogin.ResolveAccount(sub));

    [Fact]
    public void Unknown_mode_never_falls_back_to_demo()
    {
        var config = new ConfigurationManager();
        Assert.False(LoginMode.FromConfiguration(config).UseKeycloak);
        config["Authentication:Mode"] = "OpenIdConnect";
        Assert.True(LoginMode.FromConfiguration(config).UseKeycloak);
        config["Authentication:Mode"] = "typo";
        Assert.Throws<InvalidOperationException>(() => LoginMode.FromConfiguration(config));
    }
}
