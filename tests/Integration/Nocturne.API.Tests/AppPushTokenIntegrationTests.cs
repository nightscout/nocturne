using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>Apps that people connected register, replace, list and remove push tokens.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class AppPushTokenIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Route = "/api/v4/app-push-tokens";
    private const string AppId = "org.example.follow";

    private readonly List<HttpClient> _clients = [];
    private Guid _person;
    private string _directToken = null!;

    private List<string> AllowedAppIds => Fixture.Services.GetRequiredService<IOptionsMonitor<AppPushOptions>>().CurrentValue.AllowedAppIds;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        AllowedAppIds.Add(AppId);
        await using var conn = await OpenPostgresAsync();
        (_person, _directToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Widget Person");
    }

    public override async Task DisposeAsync()
    {
        AllowedAppIds.Clear();
        (await AuthenticatedClient.DeleteAsync("/api/v4/share")).EnsureSuccessStatusCode();
        _clients.ForEach(client => client.Dispose());
        await base.DisposeAsync();
    }

    private static string NewToken() => Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray()).ToLowerInvariant();

    private static JsonObject Body(string token, string install = "install-1", string environment = "production", string appId = AppId, string kind = "widget") =>
        new() { ["kind"] = kind, ["installId"] = install, ["token"] = token, ["environment"] = environment, ["appId"] = appId };

    private HttpClient Keep(HttpClient client)
    {
        _clients.Add(client);
        return client;
    }

    /// <summary>An app that <paramref name="subject"/> connected on the consent page of <paramref name="host"/>.</summary>
    private async Task<HttpClient> ConnectAppAsync(Guid subject, string scope = Scope.GlucoseRead, string? host = null)
    {
        using var session = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject));
        session.DefaultRequestHeaders.Host = host ?? Fixture.TenantHost;
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(session, scope: scope);
        var flow = await AuthTestHelpers.ExecutePkceFlowAsync(session, clientId, scope: scope);
        var app = Keep(AuthTestHelpers.CreateBearerClient(Fixture, flow.AccessToken));
        app.DefaultRequestHeaders.Host = host ?? Fixture.TenantHost;
        return app;
    }

    private async Task<Guid> NewPersonAsync(string name)
    {
        await using var conn = await OpenPostgresAsync();
        return (await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name)).SubjectId;
    }

    private static async Task<Guid> RegisterAsync(HttpClient app, JsonObject body)
    {
        var response = await app.PostAsJsonAsync(Route, body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!["registration"]!["id"]!.GetValue<Guid>();
    }

    private static async Task<JsonArray> ListAsync(HttpClient app) => JsonNode.Parse(await app.GetStringAsync(Route))!.AsArray();

    private async Task<List<AppPushTokenEntity>> RowsAsync(Guid? tenant = null)
    {
        await using var db = Fixture.CreateDbContext(tenant ?? Fixture.TenantId);
        return await db.AppPushTokens.AsNoTracking().OrderBy(t => t.CreatedAt).ToListAsync();
    }

    private async Task<List<MutationAuditLogEntity>> AuditAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.MutationAuditLog.AsNoTracking().Where(a => a.EntityType == "AppPushToken" && a.ActorSubjectId == _person).OrderBy(a => a.CreatedAt).ToListAsync();
    }

    [Fact]
    public async Task An_app_registers_replaces_lists_and_removes_its_token_and_never_reads_it_back()
    {
        var app = await ConnectAppAsync(_person);
        var (first, second) = (NewToken(), NewToken());

        var registered = await app.PostAsJsonAsync(Route, Body(first.ToUpperInvariant()));
        var answer = await registered.Content.ReadAsStringAsync();
        registered.StatusCode.Should().Be(HttpStatusCode.OK, answer);
        JsonNode.Parse(answer)!["canSendPushes"]!.GetValue<bool>().Should().BeFalse();
        var id = JsonNode.Parse(answer)!["registration"]!["id"]!.GetValue<Guid>();
        (await RowsAsync()).Should().ContainSingle().Which.Token.Should().Be(first);

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.AppPushTokens.ExecuteUpdateAsync(t => t.SetProperty(e => e.LastPushedReadingAt, DateTime.UtcNow));
        var replaced = await app.PutAsJsonAsync($"{Route}/{id}", Body(second, environment: "sandbox"));
        replaced.StatusCode.Should().Be(HttpStatusCode.OK);
        var row = (await RowsAsync()).Should().ContainSingle().Which;
        (row.Id, row.SubjectId, row.Token, row.Environment, row.AppId, row.LastPushedReadingAt).Should().Be((id, _person, second, "sandbox", AppId, null));

        var listed = await app.GetStringAsync(Route);
        var entry = JsonNode.Parse(listed)!.AsArray().Should().ContainSingle().Which!;
        (entry["id"]!.GetValue<Guid>(), entry["installId"]!.GetValue<string>(), entry["environment"]!.GetValue<string>())
            .Should().Be((id, "install-1", "sandbox"));
        foreach (var text in new[] { answer, await replaced.Content.ReadAsStringAsync(), listed })
            text.Should().NotContainEquivalentOf(first).And.NotContainEquivalentOf(second).And.NotContainEquivalentOf("hash");

        (await app.DeleteAsync($"{Route}/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.DeleteAsync($"{Route}/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task One_install_holds_more_than_one_token()
    {
        var app = await ConnectAppAsync(_person);

        await RegisterAsync(app, Body(NewToken()));
        await RegisterAsync(app, Body(NewToken()));

        (await ListAsync(app)).Select(t => t!["installId"]!.GetValue<string>()).Should().Equal("install-1", "install-1");
    }

    /// <summary>
    /// The table holds kinds no endpoint takes yet. A row of one is stored here as a later version would store it, and the
    /// registrations of widgets neither count, move nor replace it.
    /// </summary>
    [Fact]
    public async Task A_token_is_unique_within_its_kind_and_the_kinds_of_one_install_do_not_meet()
    {
        const string later = "a-later-kind";
        var app = await ConnectAppAsync(_person);
        var (token, second) = (NewToken(), NewToken());
        await RegisterAsync(app, Body(token));
        await RegisterAsync(app, Body(second));
        var widget = (await RowsAsync())[0];
        AppPushTokenEntity Row(string kind, string value) => new()
        {
            SubjectId = widget.SubjectId,
            GrantId = widget.GrantId,
            Kind = kind,
            InstallId = widget.InstallId,
            Token = value,
            TokenHash = Nocturne.Infrastructure.Data.Security.CredentialHash.PushToken(value),
            Environment = "production",
            AppId = AppId,
        };
        async Task StoreAsync(params AppPushTokenEntity[] rows)
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            db.AddRange(rows.Cast<object>());
            await db.SaveChangesAsync();
        }

        await StoreAsync([Row(later, token), .. Enumerable.Range(0, AppPushTokens.MaxPerGrantAndKind).Select(_ => Row(later, NewToken()))]);
        foreach (var kind in new[] { AppPushTokenKinds.Widget, later })
            await FluentActions.Awaiting(() => StoreAsync(Row(kind, token))).Should().ThrowAsync<DbUpdateException>();
        var others = (await RowsAsync()).Where(r => r.Kind == later).ToList();

        (await RegisterAsync(app, Body(token))).Should().Be(widget.Id);
        await RegisterAsync(app, Body(NewToken()));
        (await app.PutAsJsonAsync($"{Route}/{others[0].Id}", Body(NewToken()))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var rows = await RowsAsync();
        rows.Where(r => r.Kind == later).Should().BeEquivalentTo(others);
        rows.Where(r => r.Kind == AppPushTokenKinds.Widget).Should().HaveCount(3).And.OnlyContain(r => r.InstallId == widget.InstallId);
        (await ListAsync(app)).Select(t => t!["kind"]!.GetValue<string>()).Distinct().Should().BeEquivalentTo(AppPushTokenKinds.Widget, later);
    }

    public enum Caller
    {
        Session,
        SessionCookie,
        ApiSecret,
        DirectToken,
        ExchangedDirectToken,
        GuestLink,
        ShareLink,
        Anonymous,
        AppWithoutGlucose,
    }

    private async Task<HttpClient> CallerAsync(Caller caller)
    {
        switch (caller)
        {
            case Caller.Session:
                return AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _person));
            case Caller.SessionCookie:
                var handler = new HttpClientHandler();
                handler.CookieContainer.Add(
                    Fixture.CookieOrigin, new Cookie(".Nocturne.AccessToken", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _person)));
                return Fixture.CreateHttpClient(handler);
            case Caller.ApiSecret:
                return CreateAuthenticatedClient();
            case Caller.DirectToken:
                return AuthTestHelpers.CreateBearerClient(Fixture, _directToken);
            case Caller.ExchangedDirectToken:
                var exchanged = JsonNode.Parse(await ApiClient.GetStringAsync($"/api/v2/authorization/request/{_directToken}"))!;
                return AuthTestHelpers.CreateBearerClient(Fixture, exchanged["token"]!.GetValue<string>());
            case Caller.GuestLink:
                await using (var conn = await OpenPostgresAsync())
                {
                    var (_, code) = await AuthTestHelpers.SeedGuestLinkAsync(conn, _person);
                    var guest = Fixture.CreateHttpClient(new HttpClientHandler());
                    (await guest.PostAsJsonAsync("/api/v4/guest-links/activate", new { code = $"{code[..3]}-{code[3..]}" })).EnsureSuccessStatusCode();
                    return guest;
                }
            case Caller.ShareLink:
                using (var admin = await CallerAsync(Caller.Session))
                {
                    var rotated = await admin.PostAsync("/api/v4/share/rotate", null);
                    var url = JsonNode.Parse(await rotated.Content.ReadAsStringAsync())!["url"]!.GetValue<string>();
                    (await admin.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = new[] { Scope.GlucoseRead } })).EnsureSuccessStatusCode();
                    var share = Fixture.CreateApexClient();
                    share.DefaultRequestHeaders.Host = new Uri(url).Authority;
                    return share;
                }
            case Caller.AppWithoutGlucose:
                return await ConnectAppAsync(_person, Scope.TreatmentsRead);
            default:
                return Fixture.CreateHttpClient("nocturne-api");
        }
    }

    [Theory]
    [InlineData(Caller.Session, HttpStatusCode.Forbidden)]
    [InlineData(Caller.SessionCookie, HttpStatusCode.Forbidden)]
    [InlineData(Caller.ApiSecret, HttpStatusCode.Forbidden)]
    [InlineData(Caller.DirectToken, HttpStatusCode.Forbidden)]
    [InlineData(Caller.ExchangedDirectToken, HttpStatusCode.Forbidden)]
    [InlineData(Caller.GuestLink, HttpStatusCode.Forbidden)]
    [InlineData(Caller.ShareLink, HttpStatusCode.Unauthorized)]
    [InlineData(Caller.Anonymous, HttpStatusCode.Unauthorized)]
    [InlineData(Caller.AppWithoutGlucose, HttpStatusCode.Forbidden)]
    public async Task Only_an_app_with_glucose_access_reaches_the_tokens(Caller caller, HttpStatusCode refusal)
    {
        var id = await RegisterAsync(await ConnectAppAsync(_person), Body(NewToken()));
        var before = await RowsAsync();
        var client = Keep(await CallerAsync(caller));
        if (caller is Caller.ShareLink or Caller.GuestLink)
            await Eventually.UntilAsync(
                "the link to read glucose", async () => (await client.GetAsync("/api/v1/entries.json?count=1")).StatusCode == HttpStatusCode.OK);

        HttpResponseMessage[] answers =
        [
            await client.GetAsync(Route),
            await client.PostAsJsonAsync(Route, Body(NewToken())),
            await client.PutAsJsonAsync($"{Route}/{id}", Body(NewToken())),
            await client.DeleteAsync($"{Route}/{id}"),
        ];

        answers.Select(a => a.StatusCode).Should().AllBeEquivalentTo(refusal);
        (await RowsAsync()).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Another_app_of_the_person_and_another_person_reach_no_token_of_the_grant()
    {
        var id = await RegisterAsync(await ConnectAppAsync(_person), Body(NewToken()));
        var before = await RowsAsync();
        foreach (var other in new[] { await ConnectAppAsync(_person), await ConnectAppAsync(await NewPersonAsync("Other Person")) })
        {
            (await ListAsync(other)).Should().BeEmpty();
            (await other.PutAsJsonAsync($"{Route}/{id}", Body(NewToken()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await other.DeleteAsync($"{Route}/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await RowsAsync()).Should().BeEquivalentTo(before);
    }

    /// <summary>The service itself holds a caller to the person and the grant, whichever one of the two is another's.</summary>
    [Fact]
    public async Task Neither_the_person_nor_the_grant_alone_reaches_a_token()
    {
        await RegisterAsync(await ConnectAppAsync(_person), Body(NewToken()));
        var other = await NewPersonAsync("Other Person");
        await RegisterAsync(await ConnectAppAsync(other), Body(NewToken()));
        var rows = await RowsAsync();
        var (own, foreign) = (rows.Single(r => r.SubjectId == _person), rows.Single(r => r.SubjectId == other));

        await WithTokensAsync(async tokens =>
        {
            foreach (var mixed in new[] { new AppPushOwner(own.SubjectId, foreign.GrantId), new AppPushOwner(foreign.SubjectId, own.GrantId) })
            {
                (await tokens.GetAsync(mixed, default)).Should().BeEmpty();
                (await tokens.RemoveAsync(mixed, own.Id, default)).Should().BeFalse();
                (await tokens.RegisterAsync(mixed, Write(NewToken()), null, AppPushTokens.MaxPerGrantAndKind)).Outcome.Should().Be(AppPushTokenOutcome.GrantEnded);
                (await tokens.RegisterAsync(mixed, Write(NewToken()), own.Id, AppPushTokens.MaxPerGrantAndKind)).Outcome.Should().Be(AppPushTokenOutcome.GrantEnded);
            }
        });

        (await RowsAsync()).Should().BeEquivalentTo(rows);
    }

    private static AppPushTokenWrite Write(string token) =>
        new() { Kind = AppPushTokenKinds.Widget, InstallId = "install-1", Token = token, Environment = "production", AppId = AppId };

    private async Task WithTokensAsync(Func<IAppPushTokenRepository, Task> act)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false), "test:app-push");
        await act(scope.ServiceProvider.GetRequiredService<IAppPushTokenRepository>());
    }

    [Fact]
    public async Task A_grant_that_ended_while_the_request_ran_registers_nothing()
    {
        await RegisterAsync(await ConnectAppAsync(_person), Body(NewToken()));
        var row = (await RowsAsync()).Single();
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await using var revocation = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("UPDATE oauth_grants SET revoked_at = now() WHERE id = @id", ("id", row.GrantId));

        var registration = WithTokensAsync(async tokens =>
            (await tokens.RegisterAsync(new(row.SubjectId, row.GrantId), Write(NewToken()), null, AppPushTokens.MaxPerGrantAndKind))
                .Outcome.Should().Be(AppPushTokenOutcome.GrantEnded));

        await Task.WhenAny(registration, Task.Delay(TimeSpan.FromSeconds(1)));
        registration.IsCompleted.Should().BeFalse("the revocation holds the grant");
        await revocation.CommitAsync();
        await registration;

        (await RowsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_token_registered_again_under_another_grant_moves_to_it_and_shows_nothing_of_the_earlier_one()
    {
        var token = NewToken();
        var first = await ConnectAppAsync(_person);
        var firstId = await RegisterAsync(first, Body(token, "install-of-the-first"));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.AppPushTokens.ExecuteUpdateAsync(t => t.SetProperty(e => e.LastPushedReadingAt, DateTime.UtcNow));
        var other = await NewPersonAsync("Other Person");
        var second = await ConnectAppAsync(other);

        var answer = await second.PostAsJsonAsync(Route, Body(token.ToUpperInvariant(), "install-of-the-second"));

        var text = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.Should().Be(HttpStatusCode.OK, text);
        text.Should().NotContain(firstId.ToString()).And.NotContain("install-of-the-first").And.NotContain(_person.ToString());
        var row = (await RowsAsync()).Should().ContainSingle().Which;
        (row.SubjectId, row.InstallId, row.LastPushedReadingAt).Should().Be((other, "install-of-the-second", null));
        row.Id.Should().NotBe(firstId);
        (await ListAsync(first)).Should().BeEmpty();
        (await first.DeleteAsync($"{Route}/{firstId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await first.DeleteAsync($"{Route}/{row.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_token_registered_again_by_its_app_moves_to_the_newest_install_and_one_put_in_its_place_leaves_one_row()
    {
        var (token, other) = (NewToken(), NewToken());
        var app = await ConnectAppAsync(_person);
        var id = await RegisterAsync(app, Body(token, "install-1"));

        (await RegisterAsync(app, Body(token, "install-2"))).Should().Be(id);
        (await RowsAsync()).Should().ContainSingle().Which.InstallId.Should().Be("install-2");

        var otherId = await RegisterAsync(app, Body(other));
        (await app.PutAsJsonAsync($"{Route}/{id}", Body(other))).StatusCode.Should().Be(HttpStatusCode.OK);
        var row = (await RowsAsync()).Should().ContainSingle().Which;
        (row.Id, row.Token).Should().Be((id, other));
        otherId.Should().NotBe(id);
    }

    [Fact]
    public async Task The_same_token_on_two_sites_stays_on_both_and_neither_site_reaches_the_other()
    {
        var slug = $"widget-{Guid.NewGuid():N}"[..20];
        var otherSite = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Other Site");
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync(
                """
                INSERT INTO tenant_members (id, tenant_id, subject_id, direct_permissions, sys_created_at, sys_updated_at, limit_to_24_hours)
                VALUES (@id, @tenant, @subject, '["*"]'::jsonb, now(), now(), false);
                """,
                ("id", Guid.CreateVersion7()), ("tenant", otherSite), ("subject", _person));
        var host = $"{slug}.{AuthTestHelpers.GetBaseDomain(ApiClient)}";
        var (here, there) = (await ConnectAppAsync(_person), await ConnectAppAsync(_person, host: host));
        var token = NewToken();

        var hereId = await RegisterAsync(here, Body(token));
        var thereId = await RegisterAsync(there, Body(token));

        (await RowsAsync()).Should().ContainSingle().Which.Id.Should().Be(hereId);
        (await RowsAsync(otherSite)).Should().ContainSingle().Which.Id.Should().Be(thereId);
        (await there.DeleteAsync($"{Route}/{hereId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await there.PutAsJsonAsync($"{Route}/{hereId}", Body(NewToken()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        here.DefaultRequestHeaders.Host = host;
        foreach (var answer in new[] { await here.GetAsync(Route), await here.DeleteAsync($"{Route}/{thereId}"), await here.PostAsJsonAsync(Route, Body(NewToken())) })
            answer.IsSuccessStatusCode.Should().BeFalse("the app is connected to the first site alone");
        (await RowsAsync(otherSite)).Should().ContainSingle().Which.Token.Should().Be(token);
        (await RowsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData("DELETE FROM oauth_grants WHERE id = @grant")]
    [InlineData("DELETE FROM subjects WHERE id = @subject")]
    [InlineData("DELETE FROM tenants WHERE id = @tenant")]
    public async Task The_tokens_go_with_the_site_the_person_and_the_grant(string delete)
    {
        var slug = $"widget-{Guid.NewGuid():N}"[..20];
        var site = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Other Site");
        Guid person;
        await using (var conn = await OpenPostgresAsync())
            (person, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, site, "Leaving Person");
        await RegisterAsync(await ConnectAppAsync(person, host: $"{slug}.{AuthTestHelpers.GetBaseDomain(ApiClient)}"), Body(NewToken()));
        var row = (await RowsAsync(site)).Single();

        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(site);
            await conn.ExecuteAsync(delete, ("grant", row.GrantId), ("subject", row.SubjectId), ("tenant", site));
        }

        (await RowsAsync(site)).Should().BeEmpty();
    }

    /// <summary>A person's and a site's grants go with them, so a delete alone does not show that each key deletes the tokens.</summary>
    [Fact]
    public async Task Each_foreign_key_of_the_table_deletes_its_rows()
    {
        await using var conn = await OpenPostgresAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT confrelid::regclass::text || ' ' || confdeltype::text FROM pg_constraint
            WHERE conrelid = 'app_push_tokens'::regclass AND contype = 'f' ORDER BY 1
            """;
        var keys = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                keys.Add(reader.GetString(0));
        }

        keys.Should().Equal("oauth_grants c", "subjects c", "tenants c");
    }

    /// <summary>The visitors of a demo site are one account, so a token of one would be in front of the others.</summary>
    [Fact]
    public async Task The_shared_visitor_of_a_demo_registers_nothing()
    {
        var app = await ConnectAppAsync(_person);
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync("UPDATE subjects SET is_demo_subject = true WHERE id = @id", ("id", _person));

        (await app.PostAsJsonAsync(Route, Body(NewToken()))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_limit_of_a_grant_holds_with_requests_at_once_and_does_not_stop_a_token_it_has()
    {
        var app = await ConnectAppAsync(_person);
        var kept = NewToken();
        await RegisterAsync(app, Body(kept));
        for (var i = 2; i < AppPushTokens.MaxPerGrantAndKind; i++)
            await RegisterAsync(app, Body(NewToken()));

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => app.PostAsJsonAsync(Route, Body(NewToken()))));

        answers.Count(a => a.StatusCode == HttpStatusCode.OK).Should().Be(1);
        answers.Count(a => a.StatusCode == HttpStatusCode.Conflict).Should().Be(5);
        (await answers.First(a => a.StatusCode == HttpStatusCode.Conflict).Content.ReadAsStringAsync()).Should().Contain("too_many_tokens");
        (await RowsAsync()).Should().HaveCount(AppPushTokens.MaxPerGrantAndKind);
        await RegisterAsync(app, Body(kept, "install-2"));
        await RegisterAsync(await ConnectAppAsync(_person), Body(NewToken()));
    }

    [Fact]
    public async Task One_token_that_several_apps_register_at_once_ends_with_one_of_them()
    {
        var apps = new List<HttpClient>();
        for (var i = 0; i < 4; i++)
            apps.Add(await ConnectAppAsync(_person));

        for (var round = 0; round < 5; round++)
        {
            var token = NewToken();
            var answers = await Task.WhenAll(apps.Select(app => app.PostAsJsonAsync(Route, Body(token))));

            answers.Select(a => a.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
            (await RowsAsync()).Where(r => r.Token == token).Should().ContainSingle();
        }
    }

    [Fact]
    public async Task The_audit_log_has_the_registration_and_the_removal_and_not_the_same_registration_again()
    {
        var token = NewToken();
        var app = await ConnectAppAsync(_person);

        var id = await RegisterAsync(app, Body(token));
        var firstAt = (await RowsAsync()).Single().LastRegisteredAt;
        await RegisterAsync(app, Body(token));
        (await RowsAsync()).Single().LastRegisteredAt.Should().BeAfter(firstAt);
        (await AuditAsync()).Select(a => a.Action).Should().Equal("create");

        var replacement = NewToken();
        (await app.PutAsJsonAsync($"{Route}/{id}", Body(replacement))).EnsureSuccessStatusCode();
        (await app.DeleteAsync($"{Route}/{id}")).EnsureSuccessStatusCode();

        var audit = await AuditAsync();
        audit.Select(a => (a.Action, a.EntityId, a.ActorSubjectId)).Should().Equal(("create", id, _person), ("update", id, _person), ("delete", id, _person));
        audit[1].ChangesJson.Should().Contain("[redacted]");
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM mutation_audit_log a
            WHERE EXISTS (SELECT 1 FROM unnest(@needles) n WHERE a::text ILIKE '%' || n || '%')
            """;
        command.Parameters.AddWithValue("needles", new[]
        {
            token, replacement, Nocturne.Infrastructure.Data.Security.CredentialHash.PushToken(token),
        });
        (await command.ExecuteScalarAsync()).Should().Be(0L);
    }

    [Fact]
    public async Task No_log_no_trace_and_no_error_text_holds_the_token()
    {
        using var logged = new LogCapture();
        Fixture.Services.GetRequiredService<ILoggerFactory>().AddProvider(logged);
        var traced = new ConcurrentBag<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => traced.Add(
                $"{activity.DisplayName} {string.Join(' ', activity.TagObjects.Select(t => t.Value))} "
                + string.Join(' ', activity.Events.SelectMany(e => e.Tags).Select(t => t.Value))),
        };
        ActivitySource.AddActivityListener(listener);
        var app = await ConnectAppAsync(_person);
        var token = NewToken();
        var errors = new List<string>();

        var id = await RegisterAsync(app, Body(token));
        await RegisterAsync(await ConnectAppAsync(_person), Body(token));
        errors.Add(await (await app.PutAsJsonAsync($"{Route}/{id}", Body(token))).Content.ReadAsStringAsync());
        errors.Add(await (await app.PostAsJsonAsync(Route, Body(token + "zz"))).Content.ReadAsStringAsync());
        errors.Add(await (await app.PostAsJsonAsync(Route, Body(token, environment: token))).Content.ReadAsStringAsync());
        errors.Add(await (await app.PostAsJsonAsync(Route, Body(token, appId: token))).Content.ReadAsStringAsync());
        errors.Add(await (await app.PostAsJsonAsync(
            Route, new JsonObject { ["token"] = token, ["installId"] = new JsonObject { ["a"] = 1 } })).Content.ReadAsStringAsync());

        errors.Should().OnlyContain(e => e.Length > 0 && !e.Contains(token, StringComparison.OrdinalIgnoreCase));
        logged.Messages.Should().NotBeEmpty().And.NotContain(m => m.Contains(token, StringComparison.OrdinalIgnoreCase));
        traced.Should().Contain(t => t.Contains("app-push-tokens")).And.NotContain(t => t.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Takes every line of the running API until it is disposed, which the logger factory never does.</summary>
    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        private volatile bool _stopped;

        public ConcurrentQueue<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => !_stopped;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!_stopped)
                Messages.Enqueue($"{formatter(state, exception)} {exception}");
        }

        public void Dispose() => _stopped = true;
    }

    public static TheoryData<string, JsonObject> Refused => new()
    {
        { "app_not_allowed", Body("ab", appId: "org.example.other") },
        { "app_not_allowed", Body("ab", appId: AppId.ToUpperInvariant()) },
        { "must be widget", Body("ab", kind: "live-activity") },
        { "must be widget", Body("ab", kind: "Widget") },
        { "must be widget", Body("ab", kind: "") },
        { "environment", Body("ab", environment: "Production") },
        { "environment", Body("ab", environment: "development") },
        { "environment", Body("ab", environment: "") },
        { "token", Body("") },
        { "token", Body("abc") },
        { "token", Body("zz") },
        { "token", Body("ab\n") },
        { "token", Body(new string('a', 514)) },
        { "installId", Body("ab", install: "") },
        { "installId", Body("ab", install: "a b") },
        { "installId", Body("ab", install: "\0") },
        { "installId", Body("ab", install: new string('a', 65)) },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_registration_the_server_cannot_take_is_refused(string reason, JsonObject body)
    {
        var app = await ConnectAppAsync(_person);

        var answer = await app.PostAsJsonAsync(Route, body);

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await answer.Content.ReadAsStringAsync()).Should().ContainEquivalentOf(reason);
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task With_no_app_allowed_every_registration_is_refused()
    {
        var app = await ConnectAppAsync(_person);
        new AppPushOptions().AllowedAppIds.Should().BeEmpty();
        AllowedAppIds.Clear();

        (await app.PostAsJsonAsync(Route, Body(NewToken()))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await RowsAsync()).Should().BeEmpty();
    }
}
