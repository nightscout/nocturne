using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Connectors;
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
        Refuse(refusal);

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
    public async Task A_document_the_history_did_not_take_is_given_again_by_the_next_sync()
    {
        _store.FailAidConfigurations = true;
        (await SyncAsync(AccessToken)).Success.Should().BeTrue();
        _store.FailAidConfigurations = false;
        await SyncAsync(AccessToken);
        await SyncAsync(AccessToken);

        _store.AidConfigurations.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_sync_without_device_statuses_does_not_ask()
    {
        await SyncAsync(AccessToken, types: SyncDataType.Glucose);

        Asked().Should().BeEmpty();
    }

    [Theory]
    [InlineData("4.0.1", true)]
    [InlineData("4.0.0-beta1", true)]
    [InlineData("10.1", true)]
    [InlineData("3.4.2.6", false)]
    [InlineData("dev", false)]
    [InlineData("", false)]
    public async Task Without_an_access_token_the_person_is_told_when_AAPS_4_uploads_to_the_site(string version, bool told)
    {
        _records = () => Json(Status(version));

        await SyncAsync("the-secret-of-the-site");

        (await NotPermittedAsync()).Should().Be(told ? AapsSettingsNotPermitted.NoToken : null);
        _store.AidConfigurations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""[{"_id":"665f1f77bcf86cd799439011","created_at":"2026-12-20T11:55:00Z","app":"Trio","pump":{"extended":{"Version":"4.0.1"}}}]""")]
    [InlineData("""[{"_id":"665f1f77bcf86cd799439011","created_at":"2026-12-20T11:55:00Z","app":4,"pump":{"extended":{"Version":"4.0.1"}}}]""")]
    [InlineData("""[{"_id":"665f1f77bcf86cd799439011","created_at":"2026-12-20T11:55:00Z","app":"AAPS","pump":{"extended":{"Version":null}}}]""")]
    [InlineData("""[{"_id":"665f1f77bcf86cd799439011","created_at":"2026-12-20T11:55:00Z","app":"AAPS","pump":{"extended":{}}}]""")]
    [InlineData("""[{"_id":"665f1f77bcf86cd799439011","created_at":"2026-12-20T11:55:00Z","app":"AAPS"}]""")]
    public async Task A_status_that_names_no_AAPS_4_tells_nothing(string statuses)
    {
        _records = () => Json(statuses);

        (await SyncAsync("the-secret-of-the-site")).Success.Should().BeTrue();

        (await NotPermittedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task The_note_stays_while_AAPS_uploads_nothing_new_and_goes_when_a_token_reads_the_settings()
    {
        _records = () => Json(Status("4.0.1"));
        await SyncAsync("the-secret-of-the-site");
        _records = () => Json("[]");
        await SyncAsync("the-secret-of-the-site");
        (await NotPermittedAsync()).Should().Be(AapsSettingsNotPermitted.NoToken);

        await SyncAsync("the-secret-of-the-site", url: $"{Site}/?token={AccessToken}");
        (await NotPermittedAsync()).Should().BeNull();

        await SyncAsync("the-secret-of-the-site");
        (await NotPermittedAsync()).Should().Be(AapsSettingsNotPermitted.NoToken);
    }

    [Fact]
    public async Task A_document_the_token_read_shows_that_AAPS_4_uploads_to_the_site()
    {
        await SyncAsync(AccessToken);
        await SyncAsync("the-secret-of-the-site");

        (await NotPermittedAsync()).Should().Be(AapsSettingsNotPermitted.NoToken);
    }

    [Theory]
    [InlineData("unknown token", AapsSettingsNotPermitted.TokenRefused)]
    [InlineData("unauthorized", AapsSettingsNotPermitted.TokenRefused)]
    [InlineData("status", AapsSettingsNotPermitted.TokenLacksRight)]
    [InlineData("forbidden", AapsSettingsNotPermitted.TokenLacksRight)]
    public async Task What_the_token_lacks_is_kept_until_the_site_gives_the_settings(string refusal, AapsSettingsNotPermitted expected)
    {
        _records = () => Json(Status("4.0.1"));
        Refuse(refusal);
        await SyncAsync(AccessToken);
        await SyncAsync("the-secret-of-the-site");
        await SyncAsync(AccessToken);
        (await NotPermittedAsync()).Should().Be(expected);

        _status = () => Json(Granted);
        _settings = () => Json(Document(1));
        await SyncAsync("other-0123456789abcdef");

        (await NotPermittedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_refused_token_of_a_site_without_AAPS_4_is_no_concern_of_the_person()
    {
        Refuse("unknown token");

        await SyncAsync(AccessToken);

        (await NotPermittedAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_site_that_does_not_refuse_the_token_ends_the_note(HttpStatusCode answer)
    {
        _records = () => Json(Status("4.0.1"));
        await SyncAsync("the-secret-of-the-site");
        _settings = () => new(answer);

        await SyncAsync(AccessToken);

        (await NotPermittedAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "<html>")]
    [InlineData(HttpStatusCode.Forbidden, "<html>")]
    [InlineData(HttpStatusCode.Forbidden, """{"error":"blocked"}""")]
    [InlineData(HttpStatusCode.Forbidden, """{"status":"blocked"}""")]
    [InlineData(HttpStatusCode.Forbidden, """{"status":1020}""")]
    [InlineData(HttpStatusCode.Forbidden, "")]
    public async Task A_refusal_that_is_not_of_Nightscout_blames_no_token(HttpStatusCode status, string body)
    {
        _records = () => Json(Status("4.0.1"));
        _settings = () => Json(body, status);

        (await SyncAsync(AccessToken)).Success.Should().BeTrue();

        (await NotPermittedAsync()).Should().BeNull();
        var asked = Asked().Count;
        await SyncAsync(AccessToken);
        Asked().Should().HaveCount(asked, "the site is left alone for six hours");
    }

    [Fact]
    public async Task A_site_that_gives_no_answer_takes_nothing_back_and_says_nothing_about_another_token()
    {
        _records = () => Json(Status("4.0.1"));
        Refuse("forbidden");
        await SyncAsync(AccessToken);
        _clock.Advance(TimeSpan.FromHours(7));
        _settings = () => new(HttpStatusCode.InternalServerError);

        await SyncAsync(AccessToken);
        (await NotPermittedAsync()).Should().Be(AapsSettingsNotPermitted.TokenLacksRight);

        await SyncAsync("other-0123456789abcdef");
        (await NotPermittedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_refusal_the_site_took_back_does_not_return_when_it_gives_no_answer()
    {
        _records = () => Json(Status("4.0.1"));
        Refuse("forbidden");
        await SyncAsync(AccessToken);
        _clock.Advance(TimeSpan.FromHours(7));
        _settings = () => Json(Document(1));
        await SyncAsync(AccessToken);
        (await NotPermittedAsync()).Should().BeNull();
        _settings = () => new(HttpStatusCode.InternalServerError);

        await SyncAsync(AccessToken);

        (await NotPermittedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Another_site_starts_with_nothing_known()
    {
        _records = () => Json(Status("4.0.1"));
        await SyncAsync("the-secret-of-the-site");
        _records = () => Json("[]");

        await SyncAsync("the-secret-of-the-site", url: "https://other.example.com");

        (await NotPermittedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task The_note_goes_when_the_device_statuses_are_turned_off_and_not_when_one_sync_leaves_them_out()
    {
        _records = () => Json(Status("4.0.1"));
        await SyncAsync("the-secret-of-the-site");
        await SyncAsync("the-secret-of-the-site", types: SyncDataType.Glucose);
        (await NotPermittedAsync()).Should().Be(AapsSettingsNotPermitted.NoToken);

        await SyncAsync("the-secret-of-the-site", types: SyncDataType.Glucose, deviceStatus: false);

        (await NotPermittedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Neither_the_address_nor_the_credential_is_kept()
    {
        _records = () => Json(Status("4.0.1"));
        Refuse("unknown token");

        await SyncAsync(AccessToken);

        (await StoredAsync())!.ToJsonString().Should().NotContain("example").And.NotContain(AccessToken)
            .And.NotContain(NightscoutConnectorService.ComputeApiSecretHash(AccessToken));
    }

    private void Refuse(string refusal)
    {
        switch (refusal)
        {
            case "unknown token": _status = () => Json("""{"status":"ok","authorized":null}"""); break;
            case "status": _status = () => Json("""{"status":401,"message":"Unauthorized"}""", HttpStatusCode.Unauthorized); break;
            case "unauthorized": _settings = () => Json("""{"status":401,"message":"Bad access token or JWT"}""", HttpStatusCode.Unauthorized); break;
            case "forbidden": _settings = () => Json("""{"status":403,"message":"Missing permission api:settings:read"}""", HttpStatusCode.Forbidden); break;
        }
    }

    private Task<JsonNode?> StoredAsync() =>
        _store.State.VendorAsync(DataSources.NightscoutConnector, ConnectorAapsSettings.VendorStateKey);

    private async Task<AapsSettingsNotPermitted?> NotPermittedAsync() =>
        ConnectorAapsSettings.FromStored(await StoredAsync())?.NotPermitted;

    private static string Status(string version) =>
        """[{"_id":"665f1f77bcf86cd799439011","created_at":"2026-12-20T11:55:00Z","app":"AAPS","pump":{"extended":{"Version":"AT"}}}]"""
            .Replace("AT", version);

    private Task<SyncResult> SyncAsync(
        string secret, string url = Site, SyncDataType types = SyncDataType.DeviceStatus, bool deviceStatus = true)
    {
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());
        var service = new NightscoutConnectorService(
            new HttpClient(_site), Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(), NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(), registration.Object, _lookups, SettableTenantAccessor.Resolved(), _clock, _store);
        return service.SyncDataAsync(
            new SyncRequest { DataTypes = [types] },
            new NightscoutConnectorConfiguration { Url = url, ApiSecret = secret, SyncDeviceStatus = deviceStatus }, CancellationToken.None);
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
