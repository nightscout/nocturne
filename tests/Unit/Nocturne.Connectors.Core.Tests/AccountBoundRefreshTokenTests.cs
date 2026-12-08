using FluentAssertions;
using Nocturne.Connectors.Core.Extensions;
using Xunit;

namespace Nocturne.Connectors.Core.Tests;

public class AccountBoundRefreshTokenTests
{
    [Theory]
    [InlineData("a@example.com", "token", "a@example.com", "token")]
    [InlineData("A@Example.com", "token", "a@example.com", "token")]
    [InlineData("b@example.com", "token", "a@example.com", null)]
    [InlineData("a@example.com", "token", null, null)]
    [InlineData("a@example.com", "token", "", null)]
    [InlineData("a@example.com", null, "a@example.com", null)]
    [InlineData("a@example.com", "", "a@example.com", null)]
    [InlineData(null, "token", "a@example.com", null)]
    public void For_UsesAStoredTokenOnlyForTheAccountItWasIssuedTo(
        string? username, string? token, string? tokenUsername, string? expected) =>
        AccountBoundRefreshToken.For(username, token, tokenUsername).Should().Be(expected);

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
}
