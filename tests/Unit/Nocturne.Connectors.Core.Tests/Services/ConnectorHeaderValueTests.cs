using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A connector sends only header values a header carries (<see cref="ConnectorHeaderValue"/>): the
/// rule, the settings that declare it, a sync's refusal to start, and what a connector client puts
/// on the wire, read from a loopback server.
/// </summary>
public class ConnectorHeaderValueTests
{
    private const string PrintableAscii =
        " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";

    private const string SettingsRefusal =
        "Not syncing: AccessToken, UserId have a character that Nocturne cannot send. "
        + "Use only the letters A to Z, digits, spaces and the symbols on a US keyboard. Remove tabs and line breaks.";

    private const string SessionRefusal =
        "Nocturne did not send a request. The 'X-Session' header of the request has a character that Nocturne cannot send.";

    [Theory]
    [InlineData("")]
    [InlineData("token")]
    [InlineData(PrintableAscii)]
    public void Carries_VisibleAsciiAndSpaces(string value) =>
        ConnectorHeaderValue.Carries(value).Should().BeTrue();

    [Theory]
    [InlineData("a\r\nb")]
    [InlineData("a\rb")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("a\tb")]
    [InlineData("a\u001fb")]
    [InlineData("a\u007fb")]
    [InlineData("a\u0080b")]
    [InlineData("a\u00f6b")]
    [InlineData("a\u4e2db")]
    public void Carries_NoControlCharacterAndNothingAboveAscii(string value) =>
        ConnectorHeaderValue.Carries(value).Should().BeFalse();

    [Fact]
    public void PropertiesNoHeaderCarries_NamesOnlyTheDeclaredSettingsThatHoldSuchAValue()
    {
        new HeaderConfig { AccessToken = "to\0ken", UserId = "1\n2", Username = "na\u00efve" }
            .PropertiesNoHeaderCarries().Should().Equal("AccessToken", "UserId");

        new HeaderConfig { AccessToken = PrintableAscii, UserId = null }
            .PropertiesNoHeaderCarries().Should().BeEmpty();
    }

    [Fact]
    public void HeaderKeyNames_AreTheStoredKeysOfTheDeclaredSettings() =>
        ConnectorConfigurationBinder.HeaderKeyNames(typeof(HeaderConfig)).Should().BeEquivalentTo("accessToken", "userId");

    [Fact]
    public async Task SyncDataAsync_ManualRun_SettingNoHeaderCarries_DoesNotStartAndNamesTheSettings()
    {
        var logger = new ListLogger<HeaderProbe>();
        var probe = new HeaderProbe(logger);

        var result = await probe.SyncDataAsync(
            new SyncRequest(), new HeaderConfig { AccessToken = "zq\r\nxj", UserId = "1\0" }, CancellationToken.None);

        probe.Runs.Should().Be(0);
        ShouldBeTheSettingsRefusal(result, logger);
    }

    [Fact]
    public async Task SyncDataAsync_ScheduledRun_SettingNoHeaderCarries_DoesNotStartAndNamesTheSettings()
    {
        var logger = new ListLogger<HeaderProbe>();
        var probe = new HeaderProbe(logger);

        var result = await probe.SyncDataAsync(
            new HeaderConfig { AccessToken = "zq\r\nxj", UserId = "1\0" }, CancellationToken.None);

        probe.Runs.Should().Be(0);
        ShouldBeTheSettingsRefusal(result, logger);
    }

    [Fact]
    public async Task SyncDataAsync_SettingsAHeaderCarries_Runs()
    {
        var probe = new HeaderProbe(new ListLogger<HeaderProbe>());

        var result = await probe.SyncDataAsync(
            new SyncRequest(), new HeaderConfig { AccessToken = PrintableAscii, UserId = "12" }, CancellationToken.None);

        probe.Runs.Should().Be(1);
        result.Success.Should().BeTrue();
    }

    [Theory]
    [InlineData("to\r\nken")]
    [InlineData("to\rken")]
    [InlineData("to\nken")]
    [InlineData("to\0ken")]
    [InlineData("to\tken")]
    [InlineData("to\u007fken")]
    [InlineData("t\u00f6ken")]
    public async Task ConnectorClient_RequestHeaderNoHeaderCarries_SendsNothingAndNamesTheHeader(string value)
    {
        await using var server = new WireRecordingServer();
        using var request = new HttpRequestMessage(HttpMethod.Get, server.Url);
        request.Headers.TryAddWithoutValidation("X-Carried", "ordinary");
        request.Headers.TryAddWithoutValidation("X-Session", value);

        var send = () => ConnectorClient().SendAsync(request);

        var refused = (await send.Should().ThrowAsync<OutboundRefusedException>()).Which;
        refused.Message.Should().Be(SessionRefusal);
        refused.ToString().Should().NotContain(value);
        server.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectorClient_DefaultHeaderNoHeaderCarries_SendsNothing()
    {
        await using var server = new WireRecordingServer();
        var client = ConnectorClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Session", "to\r\nken");

        var send = () => client.GetAsync(server.Url);

        await send.Should().ThrowAsync<OutboundRefusedException>();
        server.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectorClient_ContentHeaderNoHeaderCarries_SendsNothingAndNamesTheHeader()
    {
        await using var server = new WireRecordingServer();
        using var content = new StringContent("{}");
        content.Headers.TryAddWithoutValidation("X-Part", "pa\0rt");

        var send = () => ConnectorClient().PostAsync(server.Url, content);

        (await send.Should().ThrowAsync<OutboundRefusedException>())
            .Which.Message.Should().Contain("The 'X-Part' header");
        server.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectorClient_HeaderValuesAHeaderCarries_AreSentAsGiven()
    {
        await using var server = new WireRecordingServer();
        using var request = new HttpRequestMessage(HttpMethod.Get, server.Url);
        request.Headers.TryAddWithoutValidation("X-Session", $"a{PrintableAscii}z");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer direct-grant-token");

        using var response = await ConnectorClient().SendAsync(request);

        response.IsSuccessStatusCode.Should().BeTrue();
        server.Received.Should().ContainSingle();
        server.HeaderValues("X-Session").Should().Equal($"a{PrintableAscii}z");
        server.HeaderValues("Authorization").Should().Equal("Bearer direct-grant-token");
    }

    [Theory]
    [InlineData("token\n")]
    [InlineData("token\r\n")]
    [InlineData("token\t")]
    [InlineData("token ")]
    [InlineData(" \t\r\ntoken")]
    public void Trim_DropsTheSpacesTabsAndLineBreaksAround(string value) =>
        ConnectorHeaderValue.Trim(value).Should().Be("token");

    [Fact]
    public void Trim_KeepsWhatIsWithin() =>
        ConnectorHeaderValue.Trim(" to\tk\r\nen\0 ").Should().Be("to\tk\r\nen\0");

    [Fact]
    public void Binding_TrimsTheDeclaredSettingsAndNoOthers()
    {
        var config = new HeaderConfig();

        ConnectorConfigurationBinder.ApplySecretsToConfig(
            new Dictionary<string, string> { ["accessToken"] = " token\r\n", ["username"] = " name\n" }, config);
        using (var json = JsonDocument.Parse("""{"userId": "\t12 "}"""))
            ConnectorConfigurationBinder.ApplyJsonToConfig(json, config);

        config.AccessToken.Should().Be("token");
        config.UserId.Should().Be("12");
        config.Username.Should().Be(" name\n");
    }

    [Fact]
    public void Binding_TrimsAValueTrimmedWhenBound()
    {
        var config = new HeaderConfig();

        ConnectorConfigurationBinder.ApplySecretsToConfig(
            new Dictionary<string, string> { ["refreshToken"] = "issued\n" }, config);

        config.IssuedId.Should().Be("issued");
    }

    /// <summary>
    /// An instance's own configuration and its <c>CONNECT_*</c> environment values are bound like a
    /// stored setting.
    /// </summary>
    [Fact]
    public void InstanceConfiguration_TrimsTheDeclaredSettingsAndNoOthers()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CONNECT_TEST_ACCESS_TOKEN"] = " token\r\n",
                ["CONNECT_TEST_USERNAME"] = " name\n",
                ["CONNECT_TEST_REFRESH_TOKEN"] = "issued\n",
                ["Connectors:Test:UserId"] = "\t12 ",
            })
            .Build();
        var config = new HeaderConfig();

        configuration.BindConnectorConfiguration(config, "Test");

        config.AccessToken.Should().Be("token");
        config.UserId.Should().Be("12");
        config.IssuedId.Should().Be("issued");
        config.Username.Should().Be(" name\n");
    }

    [Fact]
    public void WithHeaderValuesTrimmed_TrimsTheDeclaredSettingsAndNoOthers()
    {
        ConnectorConfigurationBinder.WithHeaderValuesTrimmed(
                typeof(HeaderConfig),
                new Dictionary<string, string> { ["accessToken"] = "token\n", ["username"] = " name\n" })
            .Should().Equal(new Dictionary<string, string> { ["accessToken"] = "token", ["username"] = " name\n" });

        using var configuration = JsonDocument.Parse("""{"userId": " 12\r\n", "username": " name\n", "lookbackDays": 3}""");
        using var trimmed = ConnectorConfigurationBinder.WithHeaderValuesTrimmed(typeof(HeaderConfig), configuration);

        trimmed.RootElement.GetProperty("userId").GetString().Should().Be("12");
        trimmed.RootElement.GetProperty("username").GetString().Should().Be(" name\n");
        trimmed.RootElement.GetProperty("lookbackDays").GetInt32().Should().Be(3);
    }

    [Fact]
    public void WithHeaderValuesTrimmed_DocumentWithNothingToTrim_IsReturnedAsGiven()
    {
        using var configuration = JsonDocument.Parse("""{"userId": "12", "username": " name\n"}""");

        ConnectorConfigurationBinder.WithHeaderValuesTrimmed(typeof(HeaderConfig), configuration)
            .Should().BeSameAs(configuration);
    }

    [Fact]
    public async Task SyncDataAsync_RequestRefused_IsSentOnceAndTheRunFailsWithTheRefusal()
    {
        await using var server = new WireRecordingServer();
        var client = ConnectorClient();
        var delays = new RecordingRetryDelayStrategy();
        var probe = new RequestProbe(new ListLogger<RequestProbe>(), delays, [ct => SendSessionAsync(client, server, ct)]);

        var result = await probe.SyncDataAsync(new SyncRequest(), new HeaderConfig(), CancellationToken.None);

        probe.Attempts.Should().Be(1);
        delays.DelayedAttempts.Should().BeEmpty();
        server.Received.Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.Message.Should().Be(SessionRefusal);
        result.Errors.Should().Equal(SessionRefusal);
    }

    /// <summary>
    /// A refusal that is not final, as a name that does not resolve, is handled as it was before
    /// refusals could be final: the connector retry loop treats it as a failed request, which does
    /// not by itself fail the run.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_RefusalThatIsNotFinal_DoesNotFailTheRun()
    {
        var probe = new RequestProbe(new ListLogger<RequestProbe>(), new RecordingRetryDelayStrategy(),
            [_ => throw new OutboundRefusedException("Could not find 'source.example'.")]);

        var result = await probe.SyncDataAsync(new SyncRequest(), new HeaderConfig(), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_OneRequestRefused_KeepsWhatTheOthersSyncedAndFailsTheRun()
    {
        await using var server = new WireRecordingServer();
        var client = ConnectorClient();
        var probe = new RequestProbe(new ListLogger<RequestProbe>(), new RecordingRetryDelayStrategy(),
        [
            ct => SendSessionAsync(client, server, ct),
            ct => client.GetAsync(server.Url, ct),
        ]);

        var result = await probe.SyncDataAsync(new SyncRequest(), new HeaderConfig(), CancellationToken.None);

        server.Received.Should().ContainSingle();
        result.Success.Should().BeFalse();
        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int> { [SyncDataType.Glucose] = RequestProbe.ItemsPerAnswer });
        result.Message.Should().Be(SessionRefusal);
        result.Errors.Should().Equal(SessionRefusal);
    }

    private static async Task<HttpResponseMessage> SendSessionAsync(
        HttpClient client, WireRecordingServer server, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, server.Url);
        request.Headers.TryAddWithoutValidation("X-Session", "to\r\nken");
        return await client.SendAsync(request, ct);
    }

    [Fact]
    public async Task SyncDataAsync_RefusalTheConnectorDoesNotCatch_FailsTheRunWithTheRefusal()
    {
        var probe = new RequestProbe(
            new ListLogger<RequestProbe>(),
            new RecordingRetryDelayStrategy(),
            [_ => throw new OutboundRefusedException(SessionRefusal, isFinal: true)],
            outsideTheRetryLoop: true);

        var result = await probe.SyncDataAsync(new SyncRequest(), new HeaderConfig(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Be(SessionRefusal);
        result.Errors.Should().Equal(SessionRefusal);
    }

    private static void ShouldBeTheSettingsRefusal(SyncResult result, ListLogger logger)
    {
        result.Success.Should().BeFalse();
        result.Message.Should().Be(SettingsRefusal);
        result.Errors.Should().Equal(SettingsRefusal);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(SettingsRefusal);
        logger.Text.Should().NotContain(text => text.Contains("xj") ||text.Contains('\0'));
    }

    private static HttpClient ConnectorClient()
    {
        const string name = "header-value-client";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient(name).ConfigureConnectorClient(null);

        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient(name);
    }

    public class HeaderConfig : BaseConnectorConfiguration
    {
        [ConnectorProperty(ConnectorPropertyKey.AccessToken, Secret = true, SentInHeader = true)]
        public string AccessToken { get; set; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.UserId, SentInHeader = true)]
        public string? UserId { get; set; }

        [ConnectorProperty(ConnectorPropertyKey.Username)]
        public string Username { get; set; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.RefreshToken, TrimmedWhenBound = true)]
        public string? IssuedId { get; set; }
    }

    /// <summary>A connector that counts the runs that start.</summary>
    public sealed class HeaderProbe(ListLogger<HeaderProbe> logger)
        : BaseConnectorService<HeaderConfig>(
            new HttpClient(),
            new ConnectorServerResolver<HeaderConfig>(null, null, null),
            logger,
            new RecordingRetryDelayStrategy(),
            TimeProvider.System,
            new StoringConnectorPublisher())
    {
        public int Runs { get; private set; }

        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, HeaderConfig config, CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    /// <summary>
    /// A connector whose run sends each request in turn and reports success, with
    /// <see cref="ItemsPerAnswer"/> glucose items for each answered one.
    /// </summary>
    internal sealed class RequestProbe(
        ListLogger<RequestProbe> logger,
        RecordingRetryDelayStrategy delays,
        IReadOnlyList<Func<CancellationToken, Task<HttpResponseMessage>>> sends,
        bool outsideTheRetryLoop = false)
        : BaseConnectorService<HeaderConfig>(
            new HttpClient(),
            new ConnectorServerResolver<HeaderConfig>(null, null, null),
            logger,
            delays,
            TimeProvider.System,
            new StoringConnectorPublisher())
    {
        public const int ItemsPerAnswer = 288;

        public int Attempts { get; private set; }

        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        protected override async Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, HeaderConfig config, CancellationToken cancellationToken)
        {
            var answered = 0;
            foreach (var send in sends)
            {
                using var response = outsideTheRetryLoop
                    ? await send(cancellationToken)
                    : await ExecuteWithRetryAsync<HttpResponseMessage>(
                        async () =>
                        {
                            Attempts++;
                            return await send(cancellationToken);
                        },
                        maxRetries: 3,
                        operationName: "probe",
                        cancellationToken: cancellationToken);
                if (response is not null)
                    answered++;
            }

            return new SyncResult
            {
                Success = true,
                Message = "Synced",
                ItemsSynced = { [SyncDataType.Glucose] = answered * ItemsPerAnswer },
            };
        }
    }
}
