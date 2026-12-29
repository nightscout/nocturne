using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Tests.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests;

public class AccountBoundRefreshTokenTests
{
    [Theory]
    [InlineData("a@example.com", "token", "a@example.com", "token")]
    [InlineData("A@Example.com", "token", "a@example.com", "token")]
    [InlineData("a@example.com", "token", "a@example.com ", "token")]
    [InlineData(" a@example.com", "token", "a@example.com", "token")]
    [InlineData("b@example.com", "token", "a@example.com", null)]
    [InlineData("a@example.com", "token", null, null)]
    [InlineData("a@example.com", "token", "", null)]
    [InlineData("a@example.com", null, "a@example.com", null)]
    [InlineData("a@example.com", "", "a@example.com", null)]
    [InlineData(null, "token", "a@example.com", null)]
    public void For_UsesAStoredTokenOnlyForTheAccountItWasIssuedTo(
        string? username, string? token, string? tokenUsername, string? expected) =>
        AccountBoundRefreshToken.For(username, token, tokenUsername).Should().Be(expected);

    [Theory]
    [InlineData("a@example.com", "A@Example.com", "token")]
    [InlineData("b@example.com", "a@example.com", null)]
    [InlineData("a@example.com", null, "token")]
    [InlineData("a@example.com", "", "token")]
    public void UnlessAnothers_RefusesOnlyATokenOfAnotherUsername(string username, string? tokenUsername, string? expected) =>
        AccountBoundRefreshToken.UnlessAnothers(username, "token", tokenUsername).Should().Be(expected);

    [Fact]
    public void Updates_WritesTheTokenAndItsUsernameTogether() =>
        AccountBoundRefreshToken.Updates("refreshToken", "token", "a@example.com").Should().BeEquivalentTo(
            new Dictionary<string, string?>
            {
                ["refreshToken"] = "token",
                [AccountBoundRefreshToken.UsernameKey] = "a@example.com",
            });

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Updates_AMissingTokenRemovesBoth(string? token) =>
        AccountBoundRefreshToken.Updates("refreshToken", token, "a@example.com").Should().BeEquivalentTo(
            new Dictionary<string, string?>
            {
                ["refreshToken"] = null,
                [AccountBoundRefreshToken.UsernameKey] = null,
            });

    [Fact]
    public async Task ClearIfStoredAsync_RemovesTheTokenAndItsUsernameWhileTheRunHoldsTheRefusedOne()
    {
        var store = new ConnectorSecretStore(new()
        {
            ["password"] = "hunter2",
            ["refreshToken"] = "refused",
            [AccountBoundRefreshToken.UsernameKey] = "a@example.com",
        });
        var config = store.ReadInto(new TestConnectorConfig());

        var cleared = await AccountBoundRefreshToken.ClearIfStoredAsync(
            store.Service, config, "refreshToken", "refused", NullLogger.Instance, CancellationToken.None);

        cleared.Should().BeTrue();
        store.Current.Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "hunter2" });
    }

    [Fact]
    public async Task ClearIfStoredAsync_LeavesATokenTheRunStoredSinceAlone()
    {
        var store = new ConnectorSecretStore(new() { ["refreshToken"] = "newer" });
        var config = store.ReadInto(new TestConnectorConfig());

        var cleared = await AccountBoundRefreshToken.ClearIfStoredAsync(
            store.Service, config, "refreshToken", "refused", NullLogger.Instance, CancellationToken.None);

        cleared.Should().BeFalse();
        store.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task ClearIfStoredAsync_AStoreThatIsDownClearsNothingAndDoesNotThrow()
    {
        var store = new ConnectorSecretStore(new() { ["refreshToken"] = "refused" });
        var config = store.ReadInto(new TestConnectorConfig());
        store.Down();

        var cleared = await AccountBoundRefreshToken.ClearIfStoredAsync(
            store.Service, config, "refreshToken", "refused", NullLogger.Instance, CancellationToken.None);

        cleared.Should().BeFalse();
    }
}
