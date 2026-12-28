using System.Net;
using System.Text;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Connectors.GoogleHealth.Models;
using Nocturne.Connectors.GoogleHealth.Services;
using Xunit;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Connectors.GoogleHealth.Tests.Services;

public class GoogleHealthAuthTokenProviderTests
{
    public static IEnumerable<object[]> MalformedTokenFields() =>
        from stage in new[] { "authorization_code", "token_refresh" }
        from field in new[] { "scope", "expires_in" }
        from value in new[] { "null", "[]", "{}", "true", "42", "\"invalid\"" }
        where field != "scope" || value != "\"invalid\""
        where field != "expires_in" || value != "42"
        select new object[] { stage, field, value };

    [Theory]
    [MemberData(nameof(MalformedTokenFields))]
    public async Task Malformed_token_fields_fail_without_granting_fallback_permissions(string stage, string field, string value)
    {
        var body = field == "scope"
            ? "{\"access_token\":\"access\",\"refresh_token\":\"refresh\",\"expires_in\":3600,\"scope\":" + value + "}"
            : "{\"access_token\":\"access\",\"refresh_token\":\"refresh\",\"expires_in\":" + value + "}";
        var provider = CreateProvider(new FakeHttpHandler(_ => Json(body)));
        await provider.DiscardStaleCacheAsync(Configuration("refresh"));
        var error = await Assert.ThrowsAsync<GoogleHealthException>(async () =>
        {
            if (stage == "authorization_code")
                await provider.ExchangeAuthorizationCodeAsync("code", "verifier", ["scope-a"], default);
            else
                await provider.GetValidTokenAsync(Configuration("refresh"));
        });
        Assert.Equal("invalid_token_response", error.Message);
        Assert.Equal(stage, error.Stage);
        Assert.Null(await provider.GetCurrentSessionAsync());
    }

    [Theory]
    [InlineData("authorization_code", false)]
    [InlineData("token_refresh", false)]
    [InlineData("authorization_code", true)]
    [InlineData("token_refresh", true)]
    public async Task Scope_fallback_only_applies_when_the_property_is_absent(string stage, bool empty)
    {
        var body = "{\"access_token\":\"access\",\"refresh_token\":\"refresh\",\"expires_in\":3600" +
            (empty ? ",\"scope\":\"\"}" : "}");
        var provider = CreateProvider(new FakeHttpHandler(_ => Json(body)));
        await provider.DiscardStaleCacheAsync(Configuration("refresh"));
        GoogleHealthTokenSession session;
        if (stage == "authorization_code")
            session = await provider.ExchangeAuthorizationCodeAsync("code", "verifier", ["scope-a"], default);
        else
        {
            await provider.GetValidTokenAsync(Configuration("refresh"));
            session = (await provider.GetCurrentSessionAsync())!;
        }
        Assert.Equal(empty ? [] : new[] { "scope-a" }, session.Scopes);
    }

    [Fact]
    public async Task Durable_rotated_session_replaces_a_stale_cache()
    {
        string? posted = null;
        var provider = CreateProvider(new FakeHttpHandler(request =>
        {
            posted = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json("""{"access_token":"fresh","expires_in":3600,"token_type":"Bearer"}""");
        }));
        await provider.StoreSessionAsync(new GoogleHealthTokenSession("old-refresh", ["scope-a"], "cached", DateTimeOffset.UtcNow.AddHours(1)));
        await provider.DiscardStaleCacheAsync(Configuration("rotated-refresh"));
        Assert.Equal("fresh", await provider.GetValidTokenAsync(Configuration("rotated-refresh")));
        Assert.Contains("refresh_token=rotated-refresh", posted);
        Assert.Equal("rotated-refresh", (await provider.GetCurrentSessionAsync())!.RefreshToken);
    }

    [Fact]
    public async Task Refreshes_once_and_reuses_the_tenant_session()
    {
        var calls = 0;
        var provider = CreateProvider(new FakeHttpHandler(_ =>
        {
            calls++;
            return Json("""
                {
                  "access_token":"access-token",
                  "refresh_token":"rotated-refresh-token",
                  "expires_in":3600,
                  "token_type":"Bearer",
                  "scope":"scope-a scope-b"
                }
                """);
        }));
        var configuration = Configuration("initial-refresh-token");

        var first = await provider.GetValidTokenAsync(configuration);
        var second = await provider.GetValidTokenAsync(configuration);
        var session = await provider.GetCurrentSessionAsync();

        first.Should().Be("access-token");
        second.Should().Be("access-token");
        calls.Should().Be(1);
        session.Should().NotBeNull();
        session!.RefreshToken.Should().Be("rotated-refresh-token");
        session.Scopes.Should().Equal("scope-a", "scope-b");
        session.AccessTokenExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(50));
    }

    [Fact]
    public async Task Preserves_the_actionable_refresh_error()
    {
        var provider = CreateProvider(new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"invalid_grant\"}", Encoding.UTF8, "application/json")
        }));

        var action = () => provider.GetValidTokenAsync(Configuration("revoked-refresh-token"));

        var exception = await action.Should().ThrowAsync<GoogleHealthException>();
        exception.Which.Message.Should().Be("reconnect_required");
        exception.Which.Stage.Should().Be("token_refresh");
    }

    [Fact]
    public async Task Access_token_expires_one_minute_before_its_lifetime_ends()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(
            new FakeHttpHandler(_ => Json("""{"access_token":"access","refresh_token":"refresh","expires_in":3600}""")),
            clock: clock);
        await provider.DiscardStaleCacheAsync(Configuration("refresh"));

        await provider.GetValidTokenAsync(Configuration("refresh"));

        provider.TokenExpiresAt.Should().Be(clock.GetUtcNow().UtcDateTime.AddMinutes(59));
        (await provider.GetCurrentSessionAsync())!.AccessTokenExpiresAt
            .Should().Be(clock.GetUtcNow().AddHours(1));
        clock.Advance(TimeSpan.FromMinutes(59) - TimeSpan.FromSeconds(1));
        provider.IsTokenExpired.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(2));
        provider.IsTokenExpired.Should().BeTrue();
    }

    [Fact]
    public async Task Refresh_and_exchange_present_the_instance_client()
    {
        var posted = new List<string>();
        var provider = CreateProvider(new FakeHttpHandler(request =>
        {
            posted.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return Json("""{"access_token":"access","refresh_token":"refresh","expires_in":3600}""");
        }));

        await provider.ExchangeAuthorizationCodeAsync("code", "verifier", ["scope-a"], default);
        provider.InvalidateToken();
        await provider.GetValidTokenAsync(Configuration("refresh"));

        posted.Should().HaveCount(2).And.AllSatisfy(body =>
        {
            body.Should().Contain("client_id=client.apps.googleusercontent.com")
                .And.Contain("client_secret=client-secret");
        });
        posted[0].Should().Contain("redirect_uri=" + Uri.EscapeDataString(
            "https://example.test" + GoogleHealthPlatformOptions.CallbackPath));
        var exchange = HttpUtility.ParseQueryString(posted[0]);
        (exchange["grant_type"], exchange["code"], exchange["code_verifier"])
            .Should().Be(("authorization_code", "code", "verifier"));
        var refresh = HttpUtility.ParseQueryString(posted[1]);
        (refresh["grant_type"], refresh["refresh_token"]).Should().Be(("refresh_token", "refresh"));
    }

    [Fact]
    public async Task Malformed_cached_scopes_are_discarded_before_refreshing()
    {
        var tenantId = Guid.NewGuid();
        var cache = new ConnectorTokenCache(TimeProvider.System);
        await cache.SetAsync("GoogleHealth", tenantId, new ConnectorSession(
            "access-token",
            DateTime.UtcNow.AddHours(1),
            new Dictionary<string, string>
            {
                ["RefreshToken"] = "refresh-token",
                ["Scopes"] = "not-json",
                ["AccessTokenExpiresAt"] = DateTimeOffset.UtcNow.AddHours(1).ToString("O")
            }));
        var provider = CreateProvider(new FakeHttpHandler(_ => Json("""
            {
              "access_token":"refreshed-access-token",
              "expires_in":3600,
              "token_type":"Bearer"
            }
            """)), cache, tenantId);

        await provider.DiscardStaleCacheAsync(Configuration("refresh-token"));
        var token = await provider.GetValidTokenAsync(Configuration("refresh-token"));
        var session = await provider.GetCurrentSessionAsync();

        token.Should().Be("refreshed-access-token");
        session.Should().NotBeNull();
        session!.RefreshToken.Should().Be("refresh-token");
        session.Scopes.Should().Equal("scope-a");
    }

    [Theory]
    [InlineData("""{"refresh_token":"new","expires_in":3600}""")]
    [InlineData("""{"access_token":null,"refresh_token":"new","expires_in":3600}""")]
    [InlineData("""{"access_token":" ","refresh_token":"new","expires_in":3600}""")]
    [InlineData("""{"access_token":"access","refresh_token":"new","expires_in":0}""")]
    [InlineData("""{"access_token":"access","refresh_token":"new","expires_in":3600,"token_type":"mac"}""")]
    [InlineData("""{"access_token":"access","refresh_token":"new","expires_in":3600,"token_type":42}""")]
    [InlineData("""{"access_token":"access","refresh_token":" ","expires_in":3600}""")]
    [InlineData("""{"access_token":"access","refresh_token":42,"expires_in":3600}""")]
    public async Task A_token_answer_that_cannot_be_used_is_refused(string body)
    {
        var provider = CreateProvider(new FakeHttpHandler(_ => Json(body)));

        var exchange = await Assert.ThrowsAsync<GoogleHealthException>(
            () => provider.ExchangeAuthorizationCodeAsync("code", "verifier", ["scope-a"], default));
        var refresh = await Assert.ThrowsAsync<GoogleHealthException>(
            () => provider.GetValidTokenAsync(Configuration("refresh")));

        (exchange.Message, refresh.Message).Should().Be(("invalid_token_response", "invalid_token_response"));
    }

    [Fact]
    public async Task A_sign_in_without_a_refresh_token_asks_for_offline_access()
    {
        var provider = CreateProvider(new FakeHttpHandler(_ => Json("""{"access_token":"access","expires_in":3600}""")));

        var error = await Assert.ThrowsAsync<GoogleHealthException>(
            () => provider.ExchangeAuthorizationCodeAsync("code", "verifier", ["scope-a"], default));

        error.Message.Should().Be("offline_access_required");
    }

    [Fact]
    public async Task A_stored_sign_in_is_used_until_a_minute_before_it_ends_in_whatever_order_its_scopes_are()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(
            new FakeHttpHandler(_ => Json("""{"access_token":"refreshed","expires_in":3600}""")),
            new ConnectorTokenCache(clock), clock: clock);
        var configuration = Configuration("refresh");
        configuration.GrantedScopes = "scope-c scope-a scope-b";
        await provider.StoreSessionAsync(new GoogleHealthTokenSession(
            "refresh", ["scope-b", "scope-a", "scope-c"], "signed-in", clock.GetUtcNow().AddHours(1)));

        clock.Advance(TimeSpan.FromMinutes(59) - TimeSpan.FromSeconds(1));
        await provider.DiscardStaleCacheAsync(configuration);
        var before = await provider.GetValidTokenAsync(configuration);
        clock.Advance(TimeSpan.FromSeconds(2));
        await provider.DiscardStaleCacheAsync(configuration);
        var after = await provider.GetValidTokenAsync(configuration);

        (before, after).Should().Be(("signed-in", "refreshed"));
    }

    private static GoogleHealthAuthTokenProvider CreateProvider(
        HttpMessageHandler handler,
        ConnectorTokenCache? cache = null,
        Guid? tenantId = null,
        TimeProvider? clock = null)
    {
        var tenantAccessor = SettableTenantAccessor.Resolved(tenantId ?? Guid.NewGuid());
        return new GoogleHealthAuthTokenProvider(
            new HttpClient(handler),
            cache ?? new ConnectorTokenCache(clock ?? TimeProvider.System),
            new ConnectorServerResolver<GoogleHealthConnectorConfiguration>(null, null, null),
            tenantAccessor,
            TestPlatform.Options(),
            NullLogger<GoogleHealthAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            clock ?? TimeProvider.System);
    }

    private static GoogleHealthConnectorConfiguration Configuration(string refreshToken) => new()
    {
        SessionClientId = TestPlatform.ClientId,
        RefreshToken = refreshToken,
        GrantedScopes = "scope-a"
    };

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json")
    };

}
