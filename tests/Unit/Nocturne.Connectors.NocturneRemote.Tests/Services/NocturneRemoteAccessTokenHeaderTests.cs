using Nocturne.Core.Contracts.Multitenancy;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

/// <summary>
/// The stored access token on the wire, read from a loopback server through the client the
/// connector's installer registers. A token is sent without the whitespace around it.
/// </summary>
public class NocturneRemoteAccessTokenHeaderTests
{
    private const string EmptyPage = """{"data":[],"pagination":{"limit":2,"offset":0,"total":0}}""";

    [Theory]
    [InlineData("direct-grant-token")]
    [InlineData(" !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~ end")]
    public async Task SyncDataAsync_AccessTokenAHeaderCarries_IsSentAsStored(string accessToken)
    {
        await using var remote = new WireRecordingServer(EmptyPage);
        var logger = new ListLogger<NocturneRemoteConnectorService>();

        var result = await NewService(logger).SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            NewConfig(remote.Url, accessToken),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        remote.Received.Should().HaveCount(2, "the credential check and one page");
        remote.HeaderValues("Authorization").Should().Equal($"Bearer {accessToken}", $"Bearer {accessToken}");
    }

    [Theory]
    [InlineData("direct-grant-token\n")]
    [InlineData("direct-grant-token\r\n")]
    [InlineData("direct-grant-token\t")]
    [InlineData("direct-grant-token ")]
    [InlineData(" \t\r\ndirect-grant-token")]
    public async Task SyncDataAsync_StoredAccessTokenInWhitespace_IsSentBare(string stored)
    {
        await using var remote = new WireRecordingServer(EmptyPage);
        var logger = new ListLogger<NocturneRemoteConnectorService>();

        var result = await NewService(logger).SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            await LoadStoredAsync(remote.Url, stored),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        remote.HeaderValues("Authorization").Should().Equal("Bearer direct-grant-token", "Bearer direct-grant-token");
    }

    [Fact]
    public async Task SyncDataAsync_StoredAccessTokenNoHeaderCarriesWithinIt_SendsNothing()
    {
        await using var remote = new WireRecordingServer(EmptyPage);
        var logger = new ListLogger<NocturneRemoteConnectorService>();

        var result = await NewService(logger).SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            await LoadStoredAsync(remote.Url, " test\r\ntoken\n"),
            CancellationToken.None);

        remote.Received.Should().BeEmpty();
        ShouldNameTheSettingAndNotItsValue(result, logger, "test\r\ntoken");
    }

    [Theory]
    [InlineData("test\r\ntoken")]
    [InlineData("test\rtoken")]
    [InlineData("test\ntoken")]
    [InlineData("test\0token")]
    [InlineData("test\ttoken")]
    [InlineData("test\u007ftoken")]
    [InlineData("test-t\u00f6ken")]
    [InlineData("test-\u4e2d-token")]
    public async Task SyncDataAsync_AccessTokenNoHeaderCarries_SendsNothingAndNamesTheSetting(string accessToken)
    {
        await using var remote = new WireRecordingServer(EmptyPage);
        var logger = new ListLogger<NocturneRemoteConnectorService>();

        var result = await NewService(logger).SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            NewConfig(remote.Url, accessToken),
            CancellationToken.None);

        remote.Received.Should().BeEmpty();
        ShouldNameTheSettingAndNotItsValue(result, logger, accessToken);
    }

    [Fact]
    public async Task SyncDataAsync_ScheduledRun_AccessTokenNoHeaderCarries_SendsNothingAndNamesTheSetting()
    {
        const string accessToken = "test\r\ntoken";
        await using var remote = new WireRecordingServer(EmptyPage);
        var logger = new ListLogger<NocturneRemoteConnectorService>();

        var result = await NewService(logger).SyncDataAsync(NewConfig(remote.Url, accessToken), CancellationToken.None);

        remote.Received.Should().BeEmpty();
        ShouldNameTheSettingAndNotItsValue(result, logger, accessToken);
    }

    private static void ShouldNameTheSettingAndNotItsValue(SyncResult result, ListLogger logger, string accessToken)
    {
        const string refusal = "Not syncing: AccessToken has a character that Nocturne cannot send. "
                               + "Use only the letters A to Z, digits, spaces and the symbols on a US keyboard. Remove tabs and line breaks.";

        result.Success.Should().BeFalse();
        result.Message.Should().Be(refusal);
        result.Errors.Should().Equal(refusal);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(refusal);
        logger.Text.Should().NotContain(text => text.Contains(accessToken));
    }

    /// <summary>
    /// The configuration a sync loads for a tenant whose stored secrets hold <paramref name="accessToken"/>.
    /// </summary>
    private static Task<NocturneRemoteConnectorConfiguration> LoadStoredAsync(string url, string accessToken)
    {
        const string connector = "NocturneRemote";
        var stored = new Mock<IConnectorConfigurationService>();
        stored
            .Setup(s => s.GetConfigurationAsync(connector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = connector,
                Configuration = JsonDocument.Parse("""{"enabled": true}"""),
            });
        stored
            .Setup(s => s.GetSecretsAsync(connector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["accessToken"] = accessToken });

        return new ConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>(
                new ConnectorRegistration<NocturneRemoteConnectorConfiguration>(NewConfig(url, ""), connector),
                stored.Object,
                NullLogger<ConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>>.Instance,
                TimeProvider.System)
            .LoadForTenantAsync(CancellationToken.None);
    }

    private static NocturneRemoteConnectorConfiguration NewConfig(string url, string accessToken) => new()
    {
        Url = url,
        AccessToken = accessToken,
        MaxCount = 2,
        MaxRetryAttempts = 1,
    };

    private static NocturneRemoteConnectorService NewService(ILogger<NocturneRemoteConnectorService> logger)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new NocturneRemoteConnectorInstaller().Install(
            services,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Connectors:NocturneRemote:Enabled"] = "true",
                })
                .Build());

        var client = services.BuildServiceProvider()
            .GetRequiredService<IHttpClientFactory>()
            .CreateClient(nameof(NocturneRemoteConnectorService));

        return new NocturneRemoteConnectorService(
            client,
            Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
            logger,
            Mock.Of<IRetryDelayStrategy>(),
            new RecordLookups(),
            Mock.Of<ITenantAccessor>(),
            TimeProvider.System,
            new StoringConnectorPublisher());
    }
}
