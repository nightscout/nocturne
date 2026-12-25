using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Connectors.Core.Tests.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests;

/// <summary>
///     Saving replaces the whole secrets document, so connectors that rotate a token at
///     runtime must merge. These cover that the merge keeps what it is not asked to change, and
///     what someone else stored since the run read its secrets.
/// </summary>
public class ConnectorSecretExtensionsTests
{
    private readonly ConnectorSecretStore _store = new(new()
    {
        ["password"] = "user-password",
        ["refreshToken"] = "old-token",
    });

    private readonly TestConnectorConfig _config = new();

    public ConnectorSecretExtensionsTests() => _store.ReadInto(_config);

    private Task<bool> MergeAsync(params (string Key, string? Value)[] updates) =>
        _store.Service.MergeSecretsAsync(_config, updates.ToDictionary(u => u.Key, u => u.Value), NullLogger.Instance);

    [Fact]
    public async Task MergeSecretsAsync_KeepsSecretsItWasNotAskedToChange()
    {
        (await MergeAsync(("refreshToken", "new-token"), ("userId", "123"))).Should().BeTrue();

        _store.Current.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["password"] = "user-password",
            ["refreshToken"] = "new-token",
            ["userId"] = "123",
        });
        _config.StoredSecretsReplaced.Should().BeFalse();
    }

    [Fact]
    public async Task MergeSecretsAsync_RemovesKeysWithAClearedValue()
    {
        (await MergeAsync(("refreshToken", null))).Should().BeTrue();

        _store.Current.Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "user-password" });
    }

    [Fact]
    public async Task MergeSecretsAsync_DoesNotSave_WhenNothingChanged()
    {
        (await MergeAsync(("refreshToken", "old-token"), ("absent", null))).Should().BeFalse();

        _store.Saved.Should().BeEmpty();
        _config.StoredSecretsReplaced.Should().BeFalse();
    }

    [Fact]
    public async Task MergeSecretsAsync_ASecondWriteOfTheRunStartsFromItsFirst()
    {
        (await MergeAsync(("refreshToken", "second"))).Should().BeTrue();
        (await MergeAsync(("refreshToken", "third"))).Should().BeTrue();

        _store.Current.Should().Contain("refreshToken", "third").And.Contain("password", "user-password");
    }

    [Theory]
    [InlineData("new-token")]
    [InlineData("old-token")]
    public async Task MergeSecretsAsync_KeepsWhatAPersonSavedSinceTheRunReadItsSecrets(string token)
    {
        var saved = new Dictionary<string, string> { ["password"] = "new-password", ["refreshToken"] = "pasted" };
        _store.Current = saved;

        (await MergeAsync(("refreshToken", token))).Should().BeFalse();

        _store.Current.Should().BeSameAs(saved);
        _config.StoredSecretsReplaced.Should().BeTrue();
    }

    [Fact]
    public async Task MergeSecretsAsync_OfTwoRunsTheFirstWriteStays()
    {
        var other = _store.ReadInto(new TestConnectorConfig());
        await MergeAsync(("refreshToken", "first"));

        (await _store.Service.MergeSecretsAsync(
            other, new Dictionary<string, string?> { ["refreshToken"] = "second" }, NullLogger.Instance)).Should().BeFalse();

        _store.Current.Should().Contain("refreshToken", "first");
        other.StoredSecretsReplaced.Should().BeTrue();
    }

    [Fact]
    public async Task MergeSecretsAsync_CreatesNothingForADeletedConnector()
    {
        _store.Current = null;

        (await MergeAsync(("refreshToken", "new-token"))).Should().BeFalse();

        _store.Current.Should().BeNull();
        _config.StoredSecretsReplaced.Should().BeTrue();
    }

    [Fact]
    public async Task MergeSecretsAsync_SavesNothing_WhenTheRunReadNoSecrets()
    {
        (await _store.Service.MergeSecretsAsync(
            new TestConnectorConfig(), new Dictionary<string, string?> { ["refreshToken"] = "new-token" }, NullLogger.Instance))
            .Should().BeFalse();

        _store.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task MergeSecretsAsync_RefusesToSave_WhenAStoredSecretCouldNotBeDecrypted()
    {
        // Decryption substitutes an empty string but keeps the key, so saving would re-encrypt a
        // blank over ciphertext that may only be transiently unreadable.
        _store.Current!["password"] = string.Empty;
        _store.ReadInto(_config);

        (await MergeAsync(("refreshToken", "new-token"))).Should().BeFalse();

        _store.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task MergeSecretsAsync_SavesThroughTheRuntimePathOnly()
    {
        await MergeAsync(("refreshToken", "new-token"));

        _store.Mock.Verify(
            s => s.SaveSecretsAsync(
                It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(),
                It.IsAny<string>(), It.IsAny<ConnectorSecretSaver?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private Task<bool> TryPersistAsync() => _store.Service.TryPersistSecretsAsync(
        _config, new Dictionary<string, string?> { ["refreshToken"] = "new-token" }, NullLogger.Instance, CancellationToken.None);

    [Fact]
    public async Task TryPersistSecretsAsync_SavesTheMergedSecrets()
    {
        (await TryPersistAsync()).Should().BeTrue();

        _store.Current.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["password"] = "user-password",
            ["refreshToken"] = "new-token",
        });
    }

    [Fact]
    public async Task TryPersistSecretsAsync_AStoreThatIsDownIsReportedAsNotSavedAndDoesNotThrow()
    {
        _store.Down();

        (await TryPersistAsync()).Should().BeFalse();

        _config.StoredSecretsReplaced.Should().BeFalse("a store that did not answer proves no change");
    }

    [Fact]
    public async Task TryPersistSecretsAsync_ADefectIsNotSwallowed()
    {
        _store.OnRuntimeSave = _ => throw new InvalidOperationException("bug");

        await FluentActions.Awaiting(TryPersistAsync).Should().ThrowAsync<InvalidOperationException>();
    }
}
