using LogisticsTenderDemo.Auth;
using LogisticsTenderDemo.Core;

namespace LogisticsTenderDemo.Tests;

public class DemoAccountsTests
{
    private static readonly DemoAuthOptions Options = new() { Password = "test-only-password" };

    [Fact]
    public void Actor_survives_the_round_trip_through_claims()
    {
        foreach (var account in DemoAccounts.All)
            Assert.Equal(account, DemoAccounts.SignIn(account.UserName, Options.Password, Options)!.ToActor());
    }

    [Theory]
    [InlineData("buyer", "wrong")]
    [InlineData("buyer", null)]
    [InlineData("unknown", "test-only-password")]
    public void Wrong_credentials_are_rejected(string user, string? password) =>
        Assert.Null(DemoAccounts.SignIn(user, password, Options));

    [Fact]
    public void Roles_are_checked()
    {
        Assert.Throws<ForbiddenException>(() => DemoAccounts.All[1].RequireBuyer());
        Assert.Throws<ForbiddenException>(() => DemoAccounts.All[0].RequireCarrier());
    }
}
