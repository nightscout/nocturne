using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What happens to the push tokens of an app in each way that its access ends.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class AppPushTokenAccessEndIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : AppPushTokenTestBase(fixture, output)
{
    private const string OtherAppId = "org.example.other";

    private TenantContext Site => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    private async Task<HttpClient> SessionAsync(Guid subject) =>
        Keep(AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject)));

    private static async Task<HttpStatusCode> SendFormAsync(HttpClient client, string path, params (string Name, string Value)[] fields)
    {
        using var response = await client.PostAsync(
            $"/api/oauth/{path}", new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value))));
        return response.StatusCode;
    }

    private async Task<T> InSiteAsync<T>(TenantContext site, Func<IServiceProvider, Task<T>> act)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, site, "test:app-push");
        return await act(scope.ServiceProvider);
    }

    private Task<List<Guid>> SendableAsync(TenantContext? site = null) => InSiteAsync(site ?? Site, async services =>
        (await services.GetRequiredService<AppPushTokens>().GetSendableAsync([AppPushTokenKinds.Widget], default)).Select(t => t.Id).ToList());

    private async Task ExecuteAsync(string sql, Guid? site = null)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(site ?? Fixture.TenantId);
        await conn.ExecuteAsync(sql, ("person", Person), ("site", site ?? Fixture.TenantId));
    }

    /// <summary>Asserts that each of <paramref name="removed"/> is gone and has one audit row, which does not show the token.</summary>
    private async Task ShouldBeRemovedAsync(params AppPushTokenEntity[] removed)
    {
        (await RowsAsync()).Select(t => t.Id).Should().NotContain(removed.Select(t => t.Id));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        foreach (var token in removed)
        {
            var row = (await db.MutationAuditLog.AsNoTracking().Where(a => a.EntityId == token.Id && a.Action == "delete").ToListAsync())
                .Should().ContainSingle().Which;
            (row.TenantId, row.EntityType).Should().Be((Fixture.TenantId, "AppPushToken"));
            row.ChangesJson.Should().Contain("[redacted]").And.Contain(token.InstallId)
                .And.NotContain(token.Token).And.NotContain(token.TokenHash);
        }
    }

    /// <summary>The app on two phones of the person, and another app of theirs, each with one token.</summary>
    private async Task<(AppPushTokenEntity[] OfTheApp, AppPushTokenEntity OfTheOther, OAuthFlowResult First, OAuthFlowResult Second)> TwoPhonesAsync()
    {
        var first = await SignInAsync(Person);
        var second = await SignInAsync(Person, first.ClientId);
        Guid[] ids = [await RegisterAsync(first.App, Body(NewToken(), "phone-1")), await RegisterAsync(second.App, Body(NewToken(), "phone-2"))];
        var other = await RegisterAsync(await ConnectAppAsync(Person), Body(NewToken(), "other-app"));
        var rows = await RowsAsync();
        return ([.. rows.Where(r => ids.Contains(r.Id))], rows.Single(r => r.Id == other), first.Tokens, second.Tokens);
    }

    [Fact]
    public async Task A_revoked_grant_takes_its_tokens_and_no_others()
    {
        var (tokens, other, _, _) = await TwoPhonesAsync();

        (await (await SessionAsync(Person)).DeleteAsync($"/api/oauth/grants/{tokens[0].GrantId}")).IsSuccessStatusCode.Should().BeTrue();

        await ShouldBeRemovedAsync(tokens);
        (await RowsAsync()).Should().ContainSingle().Which.Id.Should().Be(other.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sign_out_takes_the_tokens_of_the_app_and_leaves_its_grant_and_the_other_phone_signed_in(bool withRefreshToken)
    {
        var (tokens, other, first, second) = await TwoPhonesAsync();

        (await SendFormAsync(ApiClient, "revoke", ("token", withRefreshToken ? first.RefreshToken! : first.AccessToken)))
            .Should().Be(HttpStatusCode.OK);

        await ShouldBeRemovedAsync(tokens);
        (await RowsAsync()).Should().ContainSingle().Which.Id.Should().Be(other.Id);
        (await SendableAsync()).Should().Equal(other.Id);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == tokens[0].GrantId)).RevokedAt.Should().BeNull();

        (await PostTokenAsync(first.AccessToken, "phone-1")).Should().Be(HttpStatusCode.Unauthorized, "its access token can work for some minutes more");
        await BeforeTheLastSecondAsync();
        var refreshed = await RefreshAsync(second.RefreshToken!);
        using var phone = AuthTestHelpers.CreateBearerClient(Fixture, refreshed.AccessToken);
        var again = await RegisterAsync(phone, Body(NewToken(), "phone-2"));
        if (withRefreshToken)
            await SendFormAsync(ApiClient, "revoke", ("token", first.RefreshToken!));
        (await SendableAsync()).Should().BeEquivalentTo([other.Id, again], "a sign-out sent twice takes nothing that came after it");
    }

    private async Task<HttpStatusCode> PostTokenAsync(string accessToken, string install)
    {
        using var app = AuthTestHelpers.CreateBearerClient(Fixture, accessToken);
        using var response = await app.PostAsJsonAsync(Route, Body(NewToken(), install));
        return response.StatusCode;
    }

    /// <summary>Moves the sign-outs of the site back, since an access token of the same second counts as the older one.</summary>
    private Task BeforeTheLastSecondAsync() =>
        ExecuteAsync("UPDATE oauth_refresh_tokens SET revoked_at = revoked_at - interval '2 seconds' WHERE revoked_at IS NOT NULL");

    private async Task<(string AccessToken, string RefreshToken)> RefreshAsync(string refreshToken)
    {
        using var response = await ApiClient.PostAsync("/api/oauth/token", new FormUrlEncodedContent(
            [KeyValuePair.Create("grant_type", "refresh_token"), KeyValuePair.Create("refresh_token", refreshToken)]));
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var answer = JsonNode.Parse(text)!;
        return (answer["access_token"]!.GetValue<string>(), answer["refresh_token"]!.GetValue<string>());
    }

    /// <summary>
    /// The registration has passed its authentication and waits, and the other phone keeps the grant signed in, so only
    /// what the registration reads after its wait can refuse it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_registration_that_a_sign_out_overtakes_stores_no_token(bool withRefreshToken)
    {
        var (_, other, first, _) = await TwoPhonesAsync();
        await using var conn = await OpenPostgresAsync();
        await using var hold = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("SELECT 1 FROM subjects WHERE id = @id FOR UPDATE", ("id", Person));
        var registration = PostTokenAsync(first.AccessToken, "phone-1");
        await PostgresLockWaits.UntilBlockedByAsync((await GetPostgresConnectionStringAsync())!, conn.ProcessID, registration);

        (await SendFormAsync(ApiClient, "revoke", ("token", withRefreshToken ? first.RefreshToken! : first.AccessToken)))
            .Should().Be(HttpStatusCode.OK);
        await hold.CommitAsync();

        (await registration).Should().Be(HttpStatusCode.Unauthorized);
        (await RowsAsync()).Should().ContainSingle().Which.Id.Should().Be(other.Id);
    }

    [Fact]
    public async Task A_sign_out_with_a_refresh_token_whose_replacement_was_used_takes_the_tokens()
    {
        var (app, _, tokens) = await SignInAsync(Person);
        await RegisterAsync(app, Body(NewToken()));
        var row = (await RowsAsync()).Single();
        var used = await RefreshAsync(tokens.RefreshToken!);
        var live = await RefreshAsync(used.RefreshToken);

        await SendFormAsync(ApiClient, "revoke", ("token", tokens.RefreshToken!));

        await ShouldBeRemovedAsync(row);
        await RefreshAsync(live.RefreshToken);
    }

    [Fact]
    public async Task A_sign_out_while_the_site_is_inactive_counts_when_it_is_active_again()
    {
        var (tokens, other, first, _) = await TwoPhonesAsync();
        await SetSiteActiveAsync(false);
        try
        {
            (await ApiClient.GetAsync("/api/v4/status")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendFormAsync(ApiClient, "revoke", ("token", first.RefreshToken!))).Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await SetSiteActiveAsync(true);
        }

        await ShouldBeRemovedAsync(tokens);
        (await SendableAsync()).Should().Equal(other.Id);
    }

    private async Task SetSiteActiveAsync(bool isActive)
    {
        await using var scope = Fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ITenantService>().UpdateAsync(Fixture.TenantId, "Integration", isActive);
    }

    [Fact]
    public async Task An_app_that_is_signed_out_everywhere_registers_nothing_with_an_access_token_that_still_works()
    {
        var (app, _, tokens) = await SignInAsync(Person);
        await SendFormAsync(ApiClient, "revoke", ("token", tokens.RefreshToken!));

        (await app.PostAsJsonAsync(Route, Body(NewToken()))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await RowsAsync()).Should().BeEmpty();
    }

    /// <summary>A refresh token that is used again after its replacement was used revokes the grant.</summary>
    [Fact]
    public async Task A_stolen_refresh_token_takes_the_tokens_with_the_grant()
    {
        var (app, _, tokens) = await SignInAsync(Person);
        await RegisterAsync(app, Body(NewToken()));
        var row = (await RowsAsync()).Single();
        await RefreshAsync(tokens.RefreshToken!);
        await ExecuteAsync("""
            UPDATE oauth_refresh_tokens SET revoked_at = now() - interval '1 hour', replaced_by_id = coalesce(replaced_by_id, id)
            WHERE grant_id IN (SELECT id FROM oauth_grants WHERE subject_id = @person)
            """);

        (await SendFormAsync(ApiClient, "token", ("grant_type", "refresh_token"), ("refresh_token", tokens.RefreshToken!)))
            .Should().Be(HttpStatusCode.BadRequest);

        await ShouldBeRemovedAsync(row);
    }

    [Fact]
    public async Task A_removed_member_loses_the_tokens_of_every_app()
    {
        var (tokens, other, _, _) = await TwoPhonesAsync();

        var answer = await (await SessionAsync(Fixture.OwnerSubjectId)).DeleteAsync($"/api/v4/member-invites/members/{Person}");
        answer.IsSuccessStatusCode.Should().BeTrue(await answer.Content.ReadAsStringAsync());

        await ShouldBeRemovedAsync([.. tokens, other]);
    }

    [Fact]
    public async Task A_deleted_account_takes_its_tokens_on_the_site()
    {
        var (tokens, other, _, _) = await TwoPhonesAsync();
        await using (var scope = Fixture.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ISubjectDeletion>().DeleteAsync(Person, evenLastOwner: true, default);

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.Subjects.AnyAsync(s => s.Id == Person)).Should().BeFalse();
        await ShouldBeRemovedAsync([.. tokens, other]);
    }

    [Fact]
    public async Task A_deleted_site_takes_its_tokens_and_leaves_those_of_another_site()
    {
        var here = await RegisterAsync(await ConnectAppAsync(Person), Body(NewToken()));
        var (site, _) = await OtherSiteAsync();
        (await RowsAsync(site.TenantId)).Should().ContainSingle();

        await using (var scope = Fixture.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ITenantService>().DeleteAsync(site.TenantId);

        (await RowsAsync(site.TenantId)).Should().BeEmpty();
        (await RowsAsync()).Should().ContainSingle().Which.Id.Should().Be(here);
    }

    /// <summary>Another site of the person, where an app holds a token.</summary>
    private async Task<(TenantContext Site, Guid Token)> OtherSiteAsync()
    {
        var slug = $"widget-{Guid.NewGuid():N}"[..20];
        var site = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Other Site");
        await ExecuteAsync(
            """
            INSERT INTO tenant_members (id, tenant_id, subject_id, direct_permissions, sys_created_at, sys_updated_at, limit_to_24_hours)
            VALUES (gen_random_uuid(), @site, @person, '["*"]'::jsonb, now(), now(), false);
            """, site);
        var app = await ConnectAppAsync(Person, host: $"{slug}.{AuthTestHelpers.GetBaseDomain(ApiClient)}");
        return (new TenantContext(site, slug, "Other Site", true, false), await RegisterAsync(app, Body(NewToken())));
    }

    [Fact]
    public async Task The_daily_clean_up_deletes_what_was_not_registered_for_60_days_on_its_own_site()
    {
        var app = await ConnectAppAsync(Person);
        var (old, recent) = (NewToken(), NewToken());
        await RegisterAsync(app, Body(old, "old"));
        await RegisterAsync(app, Body(recent, "recent"));
        var (otherSite, there) = await OtherSiteAsync();
        await ExecuteAsync("""
            UPDATE app_push_tokens SET created_at = now() - interval '90 days',
                last_registered_at = now() - interval '60 days' + interval '5 minutes' * (CASE install_id WHEN 'recent' THEN 1 ELSE -1 END)
            """);
        var row = (await RowsAsync()).Single(t => t.InstallId == "old");
        (await SendableAsync()).Should().NotContain(row.Id, "it gets nothing even before the clean-up runs").And.HaveCount(1);

        await InSiteAsync(Site, services => new NotificationCleanupJob(NullLogger<NotificationCleanupJob>.Instance)
            .RunAsync(new JobRun(Site, null, 0, services, DateTimeOffset.UtcNow), default));

        await ShouldBeRemovedAsync(row);
        (await RowsAsync()).Should().ContainSingle().Which.InstallId.Should().Be("recent");
        (await RowsAsync(otherSite.TenantId)).Should().ContainSingle().Which.Id.Should().Be(there);
    }

    [Fact]
    public async Task A_token_that_is_registered_again_starts_its_60_days_anew()
    {
        var app = await ConnectAppAsync(Person);
        var token = NewToken();
        var id = await RegisterAsync(app, Body(token));
        await ExecuteAsync("UPDATE app_push_tokens SET last_registered_at = now() - interval '61 days'");
        (await SendableAsync()).Should().BeEmpty();

        await RegisterAsync(app, Body(token));

        (await SendableAsync()).Should().Equal(id);
    }

    /// <summary>The ways access ends that can be undone: the token stays, gets nothing, and works again afterwards.</summary>
    [Theory]
    [InlineData("tenants SET is_active = false WHERE id = @site", "tenants SET is_active = true WHERE id = @site")]
    [InlineData("subjects SET is_active = false WHERE id = @person", "subjects SET is_active = true WHERE id = @person")]
    [InlineData("tenant_members SET paused_at = now() WHERE subject_id = @person", "tenant_members SET paused_at = NULL WHERE subject_id = @person")]
    [InlineData("tenant_members SET access_ends_at = now() - interval '1 minute' WHERE subject_id = @person", "tenant_members SET access_ends_at = NULL WHERE subject_id = @person")]
    [InlineData("tenant_members SET direct_permissions = '[\"devices.read\"]' WHERE subject_id = @person", "tenant_members SET direct_permissions = '[\"glucose.read\"]' WHERE subject_id = @person")]
    [InlineData("oauth_grants SET scopes = ARRAY['devices.read'] WHERE subject_id = @person AND grant_type = 'app'", "oauth_grants SET scopes = ARRAY['glucose.readwrite'] WHERE subject_id = @person AND grant_type = 'app'")]
    [InlineData("oauth_grants SET expires_at = now() - interval '1 minute' WHERE subject_id = @person AND grant_type = 'app'", "oauth_grants SET expires_at = now() + interval '1 day' WHERE subject_id = @person AND grant_type = 'app'")]
    [InlineData("oauth_refresh_tokens SET expires_at = now() - interval '1 minute'", "oauth_refresh_tokens SET expires_at = now() + interval '1 day'")]
    public async Task What_can_come_back_keeps_the_token_and_sends_it_nothing(string end, string restore)
    {
        var id = await RegisterAsync(await ConnectAppAsync(Person), Body(NewToken()));
        var others = await RegisterAsync(await ConnectAppAsync(await NewPersonAsync("Another Person")), Body(NewToken()));
        (await SendableAsync()).Should().BeEquivalentTo([id, others]);

        await ExecuteAsync($"UPDATE {end}");
        (await SendableAsync()).Should().NotContain(id);
        (await RowsAsync()).Should().HaveCount(2);

        await ExecuteAsync($"UPDATE {restore}");
        (await SendableAsync()).Should().BeEquivalentTo([id, others]);
    }

    [Fact]
    public async Task An_app_the_operator_no_longer_allows_gets_nothing_and_keeps_its_token()
    {
        AllowedAppIds.Add(OtherAppId);
        var app = await ConnectAppAsync(Person);
        var id = await RegisterAsync(app, Body(NewToken()));
        var other = await RegisterAsync(app, Body(NewToken(), appId: OtherAppId));

        AllowedAppIds.Remove(OtherAppId);

        (await SendableAsync()).Should().Equal(id);
        (await RowsAsync()).Select(t => t.Id).Should().BeEquivalentTo([id, other]);
    }

    [Fact]
    public async Task Only_the_tokens_of_the_kind_and_of_the_site_may_be_sent_to_and_each_says_where_it_goes()
    {
        var token = NewToken();
        var id = await RegisterAsync(await ConnectAppAsync(Person), Body(token, environment: "sandbox"));
        var (otherSite, there) = await OtherSiteAsync();
        await ExecuteAsync("INSERT INTO app_push_tokens SELECT gen_random_uuid(), tenant_id, subject_id, grant_id, 'live-activity', install_id, token, token_hash, environment, app_id, created_at, last_registered_at, last_pushed_reading_at FROM app_push_tokens");

        var target = (await InSiteAsync(Site, services =>
                services.GetRequiredService<AppPushTokens>().GetSendableAsync([AppPushTokenKinds.Widget], default)))
            .Should().ContainSingle().Which;

        (target.Id, target.Owner.SubjectId, target.Token, target.Environment, target.AppId, target.LastPushedReadingAt)
            .Should().Be((id, Person, token, "sandbox", AppId, null));
        target.ToString().Should().NotContain(token);
        (await SendableAsync(otherSite)).Should().Equal(there);
    }

    /// <summary>A registration holds the grant to its commit, so an end of access that overlaps it must wait and then see its row.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_registration_that_was_running_when_access_ended_leaves_no_token(bool isSignOut)
    {
        var (app, _, tokens) = await SignInAsync(Person);
        await RegisterAsync(app, Body(NewToken()));
        var row = (await RowsAsync()).Single();
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await using var registration = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("SELECT 1 FROM oauth_grants WHERE id = @id FOR NO KEY UPDATE", ("id", row.GrantId));
        await conn.ExecuteAsync(
            "INSERT INTO app_push_tokens SELECT gen_random_uuid(), tenant_id, subject_id, grant_id, kind, 'late', @token, @token, environment, app_id, created_at, last_registered_at, NULL FROM app_push_tokens",
            ("token", NewToken()));

        var session = await SessionAsync(Person);
        Task end = isSignOut
            ? SendFormAsync(ApiClient, "revoke", ("token", tokens.RefreshToken!))
            : session.DeleteAsync($"/api/oauth/grants/{row.GrantId}");
        await PostgresLockWaits.UntilBlockedByAsync((await GetPostgresConnectionStringAsync())!, conn.ProcessID, end);
        await registration.CommitAsync();
        await end;

        (await RowsAsync()).Should().BeEmpty();
    }
}
