using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// Which requests count as a refused key, what the notice calls the key, and who reads about it. Each
/// test has a site of its own, because the refusals are kept in memory for each site. A site handles
/// its refusals in order, so a request that must not count is followed by
/// <see cref="RefusedKeyLog.OpensAt"/> that do, and the count says whether it did.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class RefusedKeyIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string App = "xDrip+ 2026.08";

    private readonly string _slug = $"refused-{Guid.NewGuid():N}"[..20];
    private string _baseDomain = null!;
    private Guid _tenant;
    private Guid _owner;
    private string _ownerToken = null!;
    private NpgsqlConnection _conn = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _baseDomain = AuthTestHelpers.GetBaseDomain(ApiClient);
        _tenant = await AuthTestHelpers.SeedTenantAsync(Fixture, _slug, "Refused");
        _conn = await OpenPostgresAsync();
        (_owner, _ownerToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(_conn, _tenant, "Site Owner");
        await GiveRoleAsync(_owner, "owner");
        await _conn.PinTenantAsync(_tenant);
    }

    public override async Task DisposeAsync()
    {
        await _conn.DisposeAsync();
        await base.DisposeAsync();
    }

    private async Task GiveRoleAsync(Guid subject, string slug)
    {
        var role = await AuthTestHelpers.GetTenantRoleIdAsync(_conn, _tenant, slug);
        await _conn.PinTenantAsync(_tenant);
        await _conn.ExecuteAsync(
            """
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id)
            SELECT @id, m.id, @role FROM tenant_members m WHERE m.tenant_id = @tenant AND m.subject_id = @subject;
            """,
            ("id", Guid.CreateVersion7()), ("role", role), ("tenant", _tenant), ("subject", subject));
    }

    private enum KeyState
    {
        Live,
        Revoked,
        Expired,
    }

    private async Task<Guid> SeedKeyAsync(
        string token, KeyState state, string? label, string[]? scopes = null, Guid? tenant = null, Guid? subject = null,
        int createdDaysAgo = 0)
    {
        var id = Guid.CreateVersion7();
        await _conn.PinTenantAsync(tenant ?? _tenant);
        await _conn.ExecuteAsync(
            """
            INSERT INTO oauth_grants (id, tenant_id, subject_id, grant_type, scopes, label, token_hash, legacy_secret_hash, created_at, revoked_at, expires_at)
            VALUES (@id, @tenant, @subject, 'direct', @scopes, @label, @hash, @sha1, now() - make_interval(days => @age),
                CASE WHEN @revoked THEN now() END, CASE WHEN @expired THEN now() - interval '1 minute' END);
            """,
            ("id", id), ("tenant", tenant ?? _tenant), ("subject", subject ?? _owner), ("scopes", scopes ?? ["*"]),
            ("label", (object?)label ?? DBNull.Value), ("hash", HashUtils.Sha256Hex(token)), ("sha1", HashUtils.Sha1Hex(token)),
            ("age", createdDaysAgo), ("revoked", state == KeyState.Revoked), ("expired", state == KeyState.Expired));
        await _conn.PinTenantAsync(_tenant);
        return id;
    }

    private HttpClient Site()
    {
        var client = AuthTestHelpers.CreateTenantClient(Fixture, _slug, _baseDomain);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("placeholder");
        client.DefaultRequestHeaders.Remove("User-Agent");
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", App);
        return client;
    }

    private static HttpRequestMessage Send(string transport, string token, string path = "/api/v1/entries")
    {
        var separator = path.Contains('?') ? '&' : '?';
        var request = new HttpRequestMessage(HttpMethod.Get, transport switch
        {
            "?secret=" => $"{path}{separator}secret={HashUtils.Sha1Hex(token)}",
            "?token=" => $"{path}{separator}token={token}",
            "exchange" => $"/api/v2/authorization/request/{token}",
            _ => path,
        });
        if (transport is "api-secret" or "api_secret")
            request.Headers.TryAddWithoutValidation(transport, HashUtils.Sha1Hex(token));
        if (transport == "bearer")
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return request;
    }

    private async Task RefuseAsync(int times = RefusedKeyLog.OpensAt, string transport = "bearer", string token = "noc_never-a-key")
    {
        using var site = Site();
        for (var i = 0; i < times; i++)
        {
            using var response = await site.SendAsync(Send(transport, token));
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    private async Task<RefusedKeyNotice> NoticeAsync(int count)
    {
        var log = Fixture.Services.GetRequiredService<RefusedKeyLog>();
        for (var i = 0; i < 500 && (log.GetOpen(_tenant)?.Count ?? 0) < count; i++)
            await Task.Delay(20);
        var notice = log.GetOpen(_tenant);
        notice.Should().NotBeNull();
        notice!.Count.Should().Be(count);
        return notice;
    }

    /// <summary>
    /// Asserts that nothing refused so far counted: the refusals sent last are named and are the whole notice.
    /// </summary>
    private async Task NothingCountedAsync()
    {
        const string last = "The last to be refused";
        await SeedKeyAsync("noc_sent-last", KeyState.Revoked, last);
        await RefuseAsync(token: "noc_sent-last");

        var log = Fixture.Services.GetRequiredService<RefusedKeyLog>();
        bool LastIsCounted() =>
            log.GetOpen(_tenant)?.Lines.Any(l => l.Source.Label == last && l.Count == RefusedKeyLog.OpensAt) == true;
        for (var i = 0; i < 500 && !LastIsCounted(); i++)
            await Task.Delay(20);

        LastIsCounted().Should().BeTrue();
        log.GetOpen(_tenant)!.Count.Should().Be(RefusedKeyLog.OpensAt);
    }

    public static TheoryData<string> Transports => ["api-secret", "api_secret", "?secret=", "?token=", "bearer", "exchange"];

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task An_unknown_a_revoked_and_an_expired_key_count_once_a_request_on_each_way(string transport)
    {
        await SeedKeyAsync("noc_revoked-key", KeyState.Revoked, "Kitchen tablet");
        await SeedKeyAsync("noc_expired-key", KeyState.Expired, "Old phone");

        await RefuseAsync(1, transport, "noc_unknown-key");
        await RefuseAsync(1, transport, "noc_revoked-key");
        await RefuseAsync(2, transport, "noc_expired-key");

        var notice = await NoticeAsync(4);
        notice.Lines.Select(l => (l.Source.Kind, l.Source.Label, l.Count)).Should().Equal(
            (RefusedKeyKind.ExpiredKey, "Old phone", 2),
            (RefusedKeyKind.RevokedKey, "Kitchen tablet", 1),
            (RefusedKeyKind.UnknownKey, null, 1));
        notice.Lines.Should().OnlyContain(l => l.Source.App == App && l.Source.Address != null);
    }

    [Theory]
    [InlineData("/api/v1/verifyauth", HttpStatusCode.OK)]
    [InlineData("/api/v1/status.json", HttpStatusCode.Unauthorized)]
    public async Task A_route_that_needs_no_credential_counts_and_two_refused_keys_of_one_request_count_once(
        string path, HttpStatusCode answer)
    {
        await SeedKeyAsync("noc_revoked-key", KeyState.Revoked, "Kitchen tablet");
        using var site = Site();

        for (var i = 0; i < 3; i++)
        {
            using var request = Send("?token=", "noc_revoked-key", path);
            request.Headers.TryAddWithoutValidation("api-secret", HashUtils.Sha1Hex("wrong"));
            (await site.SendAsync(request)).StatusCode.Should().Be(answer);
        }

        (await NoticeAsync(3)).Lines.Should().ContainSingle().Which.Source.Label.Should().Be("Kitchen tablet");
    }

    [Fact]
    public async Task The_newest_of_several_old_keys_is_named_and_a_key_of_another_site_is_unknown()
    {
        await SeedKeyAsync("same-secret", KeyState.Revoked, "Older", createdDaysAgo: 9);
        await SeedKeyAsync("same-secret-2", KeyState.Revoked, "Unrelated");
        await _conn.ExecuteAsync(
            """
            INSERT INTO oauth_grants (id, tenant_id, subject_id, grant_type, scopes, label, legacy_secret_hash, created_at, revoked_at)
            VALUES (@id, @tenant, @subject, 'direct', ARRAY['*'], 'Newer', @sha1, now() - interval '1 day', now());
            """,
            ("id", Guid.CreateVersion7()), ("tenant", _tenant), ("subject", _owner), ("sha1", HashUtils.Sha1Hex("same-secret")));
        await SeedKeyAsync("noc_elsewhere", KeyState.Revoked, "Of another site", tenant: Fixture.TenantId, subject: Fixture.OwnerSubjectId);

        await RefuseAsync(2, "api-secret", "same-secret");
        await RefuseAsync(1, "bearer", "noc_elsewhere");

        (await NoticeAsync(3)).Lines.Select(l => (l.Source.Kind, l.Source.Label)).Should().Equal(
            (RefusedKeyKind.UnknownKey, null), (RefusedKeyKind.RevokedKey, "Newer"));
    }

    [Theory]
    [InlineData("bearer")]
    [InlineData("api-secret")]
    public async Task A_key_whose_holder_left_the_site_counts_as_revoked(string transport)
    {
        var (gone, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(_conn, Fixture.TenantId, "Gone");
        await SeedKeyAsync("noc_left-behind", KeyState.Live, "Their phone", subject: gone);

        await RefuseAsync(3, transport, "noc_left-behind");

        (await NoticeAsync(3)).Lines.Should().ContainSingle().Which.Source.Should()
            .Match<RefusedKeySource>(s => s.Kind == RefusedKeyKind.RevokedKey && s.Label == "Their phone");
    }

    private async Task<Guid> SeedPausedMemberAsync(string? accessEndsAt = null)
    {
        var (paused, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(_conn, _tenant, "Paused");
        await _conn.PinTenantAsync(_tenant);
        await _conn.ExecuteAsync(
            "UPDATE tenant_members SET paused_at = now(), access_ends_at = now() + @ends::interval WHERE tenant_id = @tenant AND subject_id = @subject;",
            ("tenant", _tenant), ("subject", paused), ("ends", (object?)accessEndsAt ?? DBNull.Value));
        return paused;
    }

    [Theory]
    [InlineData(null, RefusedKeyKind.PausedMemberKey)]
    [InlineData("1 day", RefusedKeyKind.PausedMemberKey)]
    [InlineData("-1 minute", RefusedKeyKind.RevokedKey)]
    public async Task A_key_of_a_paused_member_is_refused_and_named_as_such_until_their_access_ends(
        string? accessEndsAt, RefusedKeyKind kind)
    {
        await SeedKeyAsync("noc_paused-member", KeyState.Live, "Their phone", subject: await SeedPausedMemberAsync(accessEndsAt));

        await RefuseAsync(3, "bearer", "noc_paused-member");

        (await NoticeAsync(3)).Lines.Should().ContainSingle().Which.Source.Should()
            .Match<RefusedKeySource>(s => s.Kind == kind && s.Label == "Their phone");
    }

    [Fact]
    public async Task Every_key_and_app_connection_of_a_paused_member_is_named_by_the_pause()
    {
        var paused = await SeedPausedMemberAsync();
        await SeedKeyAsync("noc_paused-revoked", KeyState.Revoked, "Revoked", subject: paused);
        await SeedKeyAsync("noc_paused-expired", KeyState.Expired, "Expired", subject: paused);

        await RefuseAsync(1, "bearer", "noc_paused-revoked");
        await RefuseAsync(1, "api-secret", "noc_paused-expired");
        await RefuseAsync(1, "bearer", Jwt(await SeedAppConnectionAsync(revoked: true, "Their old app", paused), paused));
        await RefuseAsync(1, "bearer", Jwt(await SeedAppConnectionAsync(revoked: false, "Their app", paused, live: true), paused));

        var notice = await NoticeAsync(4);
        notice.Lines.Select(l => (l.Source.Kind, l.Source.Label)).Should().Equal(
            (RefusedKeyKind.PausedMemberAppConnection, "Their app"),
            (RefusedKeyKind.PausedMemberAppConnection, "Their old app"),
            (RefusedKeyKind.PausedMemberKey, "Expired"),
            (RefusedKeyKind.PausedMemberKey, "Revoked"));
        notice.IsOnlyOfPausedMembers.Should().BeTrue();
    }

    private string Jwt(Guid grant, Guid? subject = null)
    {
        using var scope = Fixture.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IJwtService>().GenerateAccessToken(
            new SubjectInfo { Id = subject ?? _owner, Name = "Site Owner" }, permissions: [], roles: [], scopes: ["glucose.read"],
            clientId: "app", tenantId: _tenant, lifetime: TimeSpan.FromHours(1), grantId: grant);
    }

    private async Task<Guid> SeedAppConnectionAsync(
        bool revoked, string? label, Guid? subject = null, bool live = false)
    {
        var (client, grant) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await _conn.ExecuteAsync(
            """
            INSERT INTO oauth_clients (id, tenant_id, client_id, client_name, display_name, is_known, redirect_uris, created_at, updated_at)
            VALUES (@id, @tenant, @client, 'Trio', 'Trio', false, '[]', now(), now());
            """,
            ("id", client), ("tenant", _tenant), ("client", $"client-{client:N}"));
        await _conn.ExecuteAsync(
            """
            INSERT INTO oauth_grants (id, tenant_id, client_id, subject_id, grant_type, scopes, label, created_at, revoked_at, expires_at)
            VALUES (@id, @tenant, @client, @subject, @type, ARRAY['glucose.read'], @label, now(),
                CASE WHEN @revoked THEN now() END, CASE WHEN NOT @revoked AND NOT @live THEN now() - interval '1 minute' END);
            """,
            ("id", grant), ("tenant", _tenant), ("client", client), ("subject", subject ?? _owner), ("type", OAuthGrantTypes.App),
            ("label", (object?)label ?? DBNull.Value), ("revoked", revoked), ("live", live));
        return grant;
    }

    [Fact]
    public async Task A_signed_token_counts_when_what_it_came_from_is_revoked_or_expired()
    {
        await RefuseAsync(1, "bearer", Jwt(await SeedAppConnectionAsync(revoked: true, label: null)));
        await RefuseAsync(1, "bearer", Jwt(await SeedAppConnectionAsync(revoked: false, label: "My loop")));
        await RefuseAsync(1, "bearer", Jwt(await SeedKeyAsync("noc_exchanged", KeyState.Revoked, "Tablet")));

        (await NoticeAsync(3)).Lines.Select(l => (l.Source.Kind, l.Source.Label)).Should().Equal(
            (RefusedKeyKind.RevokedKey, "Tablet"),
            (RefusedKeyKind.ExpiredAppConnection, "My loop"),
            (RefusedKeyKind.RevokedAppConnection, "Trio"));
    }

    [Fact]
    public async Task A_signed_token_that_ran_out_counts_when_what_it_came_from_ended_too()
    {
        var ended = Jwt(await SeedAppConnectionAsync(revoked: false, label: "Ended"));
        var revoked = Jwt(await SeedAppConnectionAsync(revoked: true, label: "Revoked"));

        using (Fixture.JwtClock.Shift(TimeSpan.FromHours(3)))
        {
            await RefuseAsync(1, "bearer", ended);
            await RefuseAsync(2, "bearer", revoked);
        }

        (await NoticeAsync(3)).Lines.Select(l => (l.Source.Kind, l.Source.Label, l.Count)).Should().Equal(
            (RefusedKeyKind.RevokedAppConnection, "Revoked", 2),
            (RefusedKeyKind.ExpiredAppConnection, "Ended", 1));
    }

    [Fact]
    public async Task A_signed_token_that_only_ran_out_does_not_count()
    {
        var token = Jwt(await SeedKeyAsync("noc_exchanged", KeyState.Live, "Tablet"));
        using (Fixture.JwtClock.Shift(TimeSpan.FromHours(3)))
        {
            await RefuseAsync(3, "bearer", token);
            await RefuseAsync(3, "exchange", token);
        }

        await NothingCountedAsync();
    }

    [Fact]
    public async Task What_is_no_refused_key_does_not_count()
    {
        await SeedKeyAsync("noc_narrow", KeyState.Live, "Reader", scopes: ["glucose.read"]);
        using var site = Site();

        async Task Answers(HttpStatusCode status, HttpRequestMessage request)
        {
            using (request)
            using (var response = await site.SendAsync(request))
                response.StatusCode.Should().Be(status, request.RequestUri!.ToString());
        }

        for (var i = 0; i < 3; i++)
        {
            await Answers(HttpStatusCode.Unauthorized, new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries"));

            var oldSession = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries");
            oldSession.Headers.TryAddWithoutValidation("Cookie", ".Nocturne.AccessToken=eyJhbGciOiJIUzI1NiJ9.e30.old");
            await Answers(HttpStatusCode.Unauthorized, oldSession);

            await Answers(HttpStatusCode.Forbidden, Send("bearer", "noc_narrow", "/api/v1/treatments"));

            var besideAGoodKey = Send("?secret=", "wrong");
            besideAGoodKey.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_ownerToken}");
            await Answers(HttpStatusCode.OK, besideAGoodKey);

            var wrongBearerBesideAGoodSecret = Send("bearer", "noc_wrong");
            wrongBearerBesideAGoodSecret.Headers.TryAddWithoutValidation("api-secret", HashUtils.Sha1Hex("noc_narrow"));
            await Answers(HttpStatusCode.OK, wrongBearerBesideAGoodSecret);

            var wrongSecretBesideAGoodExchange = Send("exchange", "noc_narrow");
            wrongSecretBesideAGoodExchange.Headers.TryAddWithoutValidation("api-secret", HashUtils.Sha1Hex("wrong"));
            await Answers(HttpStatusCode.OK, wrongSecretBesideAGoodExchange);

            var bridge = Send("bearer", "noc_wrong");
            bridge.Headers.TryAddWithoutValidation("User-Agent", "Nocturne-Bridge");
            await Answers(HttpStatusCode.Unauthorized, bridge);

            var wrongInstanceKey = new HttpRequestMessage(HttpMethod.Get, "/api/v1/entries");
            wrongInstanceKey.Headers.TryAddWithoutValidation("X-Instance-Key", "wrong");
            wrongInstanceKey.Headers.TryAddWithoutValidation("X-Instance-Service", "test");
            await Answers(HttpStatusCode.Unauthorized, wrongInstanceKey);
        }

        await NothingCountedAsync();
    }

    [Fact]
    public async Task A_key_beside_a_valid_session_does_not_count()
    {
        var session = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _owner);
        using var site = Site();
        for (var i = 0; i < 3; i++)
        {
            using var request = Send("?token=", "noc_wrong");
            request.Headers.TryAddWithoutValidation("Cookie", $".Nocturne.AccessToken={session}");
            (await site.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await NothingCountedAsync();
    }

    [Theory]
    [InlineData("bearer")]
    [InlineData("exchange")]
    public async Task A_key_sent_to_a_share_link_does_not_count(string transport)
    {
        string host;
        using (var scope = Fixture.Services.CreateScope())
        {
            var link = await scope.ServiceProvider.GetRequiredService<IShareLinkService>().RotateAsync(_tenant, allows: null, caller: null);
            host = new Uri(link!.Url!).Host;
        }

        using var share = Site();
        share.DefaultRequestHeaders.Host = $"{host.Split('.')[0]}.share.{_baseDomain}";
        for (var i = 0; i < 3; i++)
            (await share.SendAsync(Send(transport, "noc_wrong"))).Dispose();

        await NothingCountedAsync();
    }

    [Fact]
    public async Task A_key_refused_on_a_socket_does_not_count()
    {
        using var site = Site();
        for (var i = 0; i < 3; i++)
        {
            using var request = Send("bearer", "noc_wrong", "/hubs/data/negotiate?negotiateVersion=1");
            request.Method = HttpMethod.Post;
            (await site.SendAsync(request)).Dispose();
        }

        await NothingCountedAsync();
    }

    [Fact]
    public async Task Each_owner_gets_a_notice_and_other_members_none_and_the_sent_key_is_nowhere()
    {
        var (second, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(_conn, _tenant, "Second Owner");
        await GiveRoleAsync(second, "owner");
        await AuthTestHelpers.SeedAuthenticatedSubjectAsync(_conn, _tenant, "Other Member");
        await _conn.PinTenantAsync(_tenant);
        const string token = "noc_the-sent-secret";
        var logged = new CapturedLogs();
        Fixture.Services.GetRequiredService<ILoggerFactory>().AddProvider(logged);

        await RefuseAsync(3, "bearer", token);
        await NoticeAsync(3);

        List<(string User, string Metadata)> rows = [];
        for (var i = 0; i < 250 && rows.Count < 2; i++)
        {
            await Task.Delay(20);
            rows = await RowsAsync();
        }

        rows.Select(r => r.User).Should().BeEquivalentTo(_owner.ToString(), second.ToString());
        string[] secrets = [token, HashUtils.Sha256Hex(token), HashUtils.Sha1Hex(token), "the-sent-secret"];
        rows.Should().OnlyContain(r => !secrets.Any(r.Metadata.Contains));
        logged.Lines.Should().NotBeEmpty();
        logged.Lines.Should().NotContain(line => secrets.Any(line.Contains));
    }

    private async Task<List<(string User, string Metadata)>> RowsAsync()
    {
        await using var command = _conn.CreateCommand();
        command.CommandText =
            "SELECT user_id, metadata_json::text FROM in_app_notifications WHERE tenant_id = @tenant AND type = 'api-key-refused'";
        command.Parameters.AddWithValue("tenant", _tenant);
        await using var reader = await command.ExecuteReaderAsync();
        List<(string, string)> rows = [];
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }

    private async Task<JsonElement> AdminNotifiesAsync(Action<HttpRequestMessage> signIn, HttpMethod? method = null)
    {
        using var site = Site();
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, "/api/v1/adminnotifies");
        signIn(request);
        using var response = await site.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    [Fact]
    public async Task Only_full_access_reads_the_v1_texts_and_a_delete_clears_them()
    {
        await _conn.ExecuteAsync(
            "INSERT INTO subject_roles (subject_id, role_id) SELECT @subject, r.id FROM roles r WHERE r.name = 'admin' ON CONFLICT DO NOTHING;",
            ("subject", _owner));
        await SeedKeyAsync("noc_full", KeyState.Live, "Full");
        await SeedKeyAsync("noc_narrow", KeyState.Live, "Reader", scopes: ["glucose.read"]);
        var session = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _owner);
        await RefuseAsync();
        await NoticeAsync(3);

        Action<HttpRequestMessage>[] full =
        [
            r => r.Headers.TryAddWithoutValidation("api-secret", HashUtils.Sha1Hex("noc_full")),
            r => r.Headers.TryAddWithoutValidation("Authorization", "Bearer noc_full"),
            r => r.Headers.TryAddWithoutValidation("Cookie", $".Nocturne.AccessToken={session}"),
        ];
        foreach (var signIn in full)
        {
            var message = (await AdminNotifiesAsync(signIn)).GetProperty("message");
            message.GetProperty("notifyCount").GetInt32().Should().Be(1);
            var entry = message.GetProperty("notifies").EnumerateArray().Should().ContainSingle().Which;
            entry.GetProperty("title").GetString().Should().Be("Failed authentication");
            entry.GetProperty("message").GetString().Should().Contain("unknown key");
            entry.GetProperty("count").GetInt32().Should().Be(3);
        }

        var narrow = (await AdminNotifiesAsync(r => r.Headers.TryAddWithoutValidation("Authorization", "Bearer noc_narrow")))
            .GetProperty("message");
        narrow.GetProperty("notifies").GetArrayLength().Should().Be(0);
        narrow.GetProperty("notifyCount").GetInt32().Should().Be(1);

        await AdminNotifiesAsync(full[0], HttpMethod.Delete);
        (await AdminNotifiesAsync(full[0])).GetProperty("message").GetProperty("notifyCount").GetInt32().Should().Be(0);
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        internal IReadOnlyList<string> Lines => [.. _lines];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}
