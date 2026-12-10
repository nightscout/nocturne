using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Connectors;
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

    [Fact]
    public async Task ClearIfStoredAsync_RemovesTheTokenAndItsUsernameWhileTheStoreStillHoldsTheRefusedOne()
    {
        var saved = new Dictionary<string, string>();
        var service = new Mock<IConnectorConfigurationService>();
        service.Setup(s => s.GetSecretsAsync("Twiist", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Dictionary<string, string>
            {
                ["password"] = "hunter2",
                ["refreshToken"] = "refused",
                [AccountBoundRefreshToken.UsernameKey] = "a@example.com",
            });
        service.Setup(s => s.SaveRuntimeSecretsAsync(
                "Twiist", It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Dictionary<string, string> secrets, CancellationToken _) =>
            {
                foreach (var (key, value) in secrets) saved[key] = value;
            })
            .Returns(Task.CompletedTask);

        var cleared = await AccountBoundRefreshToken.ClearIfStoredAsync(
            service.Object, "Twiist", "refreshToken", "refused", NullLogger.Instance, CancellationToken.None);

        cleared.Should().BeTrue();
        saved.Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "hunter2" });
    }

    [Fact]
    public async Task ClearIfStoredAsync_LeavesADifferentStoredTokenAlone()
    {
        var service = new Mock<IConnectorConfigurationService>();
        service.Setup(s => s.GetSecretsAsync("Twiist", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["refreshToken"] = "newer" });

        var cleared = await AccountBoundRefreshToken.ClearIfStoredAsync(
            service.Object, "Twiist", "refreshToken", "refused", NullLogger.Instance, CancellationToken.None);

        cleared.Should().BeFalse();
        service.Verify(s => s.SaveRuntimeSecretsAsync(
            It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ClearIfStoredAsync_AStoreThatIsDownClearsNothingAndDoesNotThrow()
    {
        var service = new Mock<IConnectorConfigurationService>();
        service.Setup(s => s.GetSecretsAsync("Twiist", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConnectorStoreUnavailableException("down", new IOException()));

        var cleared = await AccountBoundRefreshToken.ClearIfStoredAsync(
            service.Object, "Twiist", "refreshToken", "refused", NullLogger.Instance, CancellationToken.None);

        cleared.Should().BeFalse();
    }
}
