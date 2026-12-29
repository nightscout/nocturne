using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Gluroo.Configurations;
using Nocturne.Connectors.Gluroo.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>The configuration AAPS 4.0 keeps in a settings document of the followed site.</summary>
public class NightscoutAapsSettingsTests
{
    private const string Site = "https://nscout.example.com";
    private const string AccessToken = "nocturne-0123456789abcdef";
    private const string Granted = """{"status":"ok","authorized":{"token":"signed.for.reader"}}""";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
    private readonly StoringConnectorPublisher _store = new();
    private readonly RecordLookups _lookups = new();
    private readonly RecordingHttpMessageHandler _site;

    private Func<HttpResponseMessage> _status = () => Json(Granted);
    private Func<HttpResponseMessage> _records = () => Json("[]");
    private Func<HttpResponseMessage> _settings = () => Json(Document(1));

    public NightscoutAapsSettingsTests() => _site = new()
    {
        Respond = uri => uri.AbsolutePath switch
        {
            "/api/v1/status.json" => _status(),
            var path when path.StartsWith("/api/v3/", StringComparison.Ordinal) => _settings(),
            "/api/v1/devicestatus.json" => _records(),
            _ => Json("[]"),
        },
    };

    [Fact]
    public async Task The_document_is_read_with_a_signed_token_and_only_what_the_history_needs_of_it_is_kept()
    {
        (await SyncAsync(secret: AccessToken)).Success.Should().BeTrue();

        var document = _store.AidConfigurations.Should().ContainSingle().Subject;
        (document.Key, document.App, document.SrvModified).Should().Be(("aaps", "AAPS", 1L));
        document.AdditionalProperties.Should().ContainSingle().Which.Value.GetString().Should().Be("{}");

        Asked().Should().Equal(
            ($"/api/v1/status.json?token={NightscoutConnectorService.ComputeApiSecretHash(AccessToken)}", null, true),
            ("/api/v3/settings/aaps?fields=app,signed,srvModified,isValid", "Bearer signed.for.reader", false));
    }

    [Fact]
    public async Task A_token_in_the_URL_is_used_and_sent_once()
    {
        await SyncAsync(secret: "the-secret-of-the-site", url: $"{Site}/?token={AccessToken}");

        _store.AidConfigurations.Should().ContainSingle();
        Asked()[0].Path.Should().Be($"/api/v1/status.json?token={AccessToken}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("the-secret-of-the-site")]
    [InlineData("0123456789abcdef0123456789abcdef01234567")]
    [InlineData("a-longer-secret-0123456789abcdef")]
    [InlineData("nocturne-0123456789ABCDEF")]
    [InlineData("Nocturne-0123456789abcdef")]
    [InlineData("größe-0123456789abcdef")]
    public async Task Without_an_access_token_the_site_is_asked_nothing_and_no_secret_goes_into_a_URL(string secret)
    {
        (await SyncAsync(secret)).Success.Should().BeTrue();

        Asked().Should().BeEmpty();
        _site.Uris.Should().NotContain(uri => uri.Query.Contains("token"));
    }

    public static TheoryData<string> Refusals => new() { "unknown token", "status", "unauthorized", "forbidden" };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_site_that_refuses_does_not_fail_the_sync_and_is_asked_again_after_six_hours(string refusal)
    {
        switch (refusal)
        {
            case "unknown token": _status = () => Json("""{"status":"ok","authorized":null}"""); break;
            case "status": _status = () => new(HttpStatusCode.Unauthorized); break;
            case "unauthorized": _settings = () => new(HttpStatusCode.Unauthorized); break;
            case "forbidden": _settings = () => new(HttpStatusCode.Forbidden); break;
        }

        var result = await SyncAsync(AccessToken);
        (result.Success, result.Reason, result.Errors.Count).Should().Be((true, null, 0));
        var asked = Asked().Count;
        asked.Should().BeGreaterThan(0);
        _store.AidConfigurations.Should().BeEmpty();

        _status = () => Json(Granted);
        _settings = () => Json(Document(1));
        _clock.Advance(TimeSpan.FromHours(5));
        await SyncAsync(AccessToken);
        Asked().Should().HaveCount(asked);

        _clock.Advance(TimeSpan.FromHours(2));
        await SyncAsync(AccessToken);
        _store.AidConfigurations.Should().ContainSingle();
    }

    [Fact]
    public async Task Another_token_is_tried_at_once()
    {
        _settings = () => new(HttpStatusCode.Forbidden);
        await SyncAsync(AccessToken);
        _settings = () => Json(Document(1));

        await SyncAsync("other-0123456789abcdef");

        _store.AidConfigurations.Should().ContainSingle();
    }

    public static TheoryData<string> Outages => new() { "broken", "page", "unreachable" };

    [Theory]
    [MemberData(nameof(Outages))]
    public async Task An_outage_does_not_fail_the_sync_and_the_next_one_asks_again(string outage)
    {
        _settings = outage switch
        {
            "broken" => () => new(HttpStatusCode.InternalServerError),
            "page" => () => Json("<html></html>"),
            _ => () => throw new HttpRequestException("no answer"),
        };
        var result = await SyncAsync(AccessToken);
        (result.Success, result.Reason, result.Errors.Count).Should().Be((true, null, 0));

        _settings = () => Json(Document(1));
        await SyncAsync(AccessToken);

        _store.AidConfigurations.Should().ContainSingle();
    }

    [Fact]
    public async Task A_site_that_hangs_ends_with_the_time_of_the_read_and_is_left_alone_for_an_hour()
    {
        _site.Hangs = uri => uri.AbsolutePath.StartsWith("/api/v3/", StringComparison.Ordinal);
        var run = SyncAsync(AccessToken);
        await Eventually.UntilAsync("the read of the settings", () => Asked().Count == 2);
        run.IsCompleted.Should().BeFalse();
        _clock.Advance(TimeSpan.FromSeconds(10));

        var result = await run;
        (result.Success, result.Reason, result.Errors.Count).Should().Be((true, null, 0));

        _site.Hangs = null;
        await SyncAsync(AccessToken);
        _store.AidConfigurations.Should().BeEmpty();
        _clock.Advance(TimeSpan.FromMinutes(61));
        await SyncAsync(AccessToken);
        _store.AidConfigurations.Should().ContainSingle();
    }

    [Fact]
    public async Task A_sync_that_could_not_read_the_device_statuses_does_not_ask()
    {
        _records = () => new(HttpStatusCode.InternalServerError);

        (await SyncAsync(AccessToken)).Success.Should().BeFalse();

        Asked().Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.Gone, "{}")]
    [InlineData(HttpStatusCode.OK, """{"status":200,"result":{"app":"AAPS"}}""")]
    [InlineData(HttpStatusCode.OK, """{"status":200,"result":{"signed":"{}","isValid":false}}""")]
    public async Task A_site_that_holds_no_document_yet_is_asked_by_the_next_sync(HttpStatusCode status, string body)
    {
        _settings = () => Json(body, status);
        (await SyncAsync(AccessToken)).Success.Should().BeTrue();
        _store.AidConfigurations.Should().BeEmpty();

        _settings = () => Json(Document(1));
        await SyncAsync(AccessToken);

        _store.AidConfigurations.Should().ContainSingle();
    }

    [Fact]
    public async Task A_document_that_did_not_change_is_not_recorded_by_each_sync()
    {
        await SyncAsync(AccessToken);
        await SyncAsync(AccessToken);
        _settings = () => Json(Document(2));
        await SyncAsync(AccessToken);

        _store.AidConfigurations.Select(document => document.SrvModified).Should().Equal(1, 2);
    }

    [Fact]
    public async Task A_sync_without_device_statuses_does_not_ask()
    {
        await SyncAsync(AccessToken, types: SyncDataType.Glucose);

        Asked().Should().BeEmpty();
    }

    [Fact]
    public async Task Gluroo_is_not_asked()
    {
        var registration = new Mock<IConnectorRegistration<GlurooConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new GlurooConnectorConfiguration());
        var gluroo = new GlurooConnectorService(
            new HttpClient(_site), Mock.Of<IConnectorServerResolver<GlurooConnectorConfiguration>>(), NullLogger<GlurooConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(), registration.Object, _lookups, SettableTenantAccessor.Resolved(), _clock, _store);

        await gluroo.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.DeviceStatus] },
            new GlurooConnectorConfiguration { Url = Site, ApiSecret = AccessToken }, CancellationToken.None);

        _site.Uris.Should().NotBeEmpty();
        Asked().Should().BeEmpty();
    }

    private Task<SyncResult> SyncAsync(string secret, string url = Site, SyncDataType types = SyncDataType.DeviceStatus)
    {
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());
        var service = new NightscoutConnectorService(
            new HttpClient(_site), Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(), NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(), registration.Object, _lookups, SettableTenantAccessor.Resolved(), _clock, _store);
        return service.SyncDataAsync(
            new SyncRequest { DataTypes = [types] },
            new NightscoutConnectorConfiguration { Url = url, ApiSecret = secret }, CancellationToken.None);
    }

    /// <summary>The requests that are no read of records, each with its authorization and whether it carried the API secret.</summary>
    private List<(string Path, string? Authorization, bool Secret)> Asked() =>
    [
        .. _site.Uris.Select((uri, i) => (uri.PathAndQuery, _site.AuthorizationHeaders[i], _site.CarriedApiSecret[i]))
            .Where(request => request.PathAndQuery.StartsWith("/api/v1/status", StringComparison.Ordinal)
                || !request.PathAndQuery.StartsWith("/api/v1/", StringComparison.Ordinal)),
    ];

    private static string Document(long srvModified) =>
        """{"status":200,"result":{"app":"AAPS","srvModified":AT,"signed":"{}","signature":"text","value":{"secret":1}}}"""
            .Replace("AT", srvModified.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
