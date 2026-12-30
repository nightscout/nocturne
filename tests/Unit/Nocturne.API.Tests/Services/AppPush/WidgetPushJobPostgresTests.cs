using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Services.Push.Tests;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Push = Nocturne.API.Services.AppPush.AppPush;

namespace Nocturne.API.Tests.Services.AppPush;

/// <summary>
/// Which widgets get a push, from the announced write through the job ledger to the sender, over a migrated PostgreSQL
/// under the runtime role and Row Level Security. A second server is a second <see cref="Server"/> over the same database.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WidgetPushJobPostgresTests(WidgetPushJobPostgresTests.Database database)
    : IClassFixture<WidgetPushJobPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("widget_push");

    private const string AppId = "org.example.phone";
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Gap = new AppPushOptions().MinimumGap;

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly List<Server> _servers = [];

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public async Task InitializeAsync()
    {
        await using var conn = await database.OpenMigratorConnectionAsync();
        await conn.ExecuteAsync("TRUNCATE job_ledger; TRUNCATE tenants CASCADE;");
    }

    public async Task DisposeAsync()
    {
        foreach (var server in _servers)
            await server.DisposeAsync();
    }

    [Fact]
    public async Task A_burst_gives_one_push()
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var server = NewServer();

        for (var i = 10; i >= 0; i--)
            await UploadAsync(server, site, Now.AddMinutes(-i));
        await server.RunAsync();
        await UploadAsync(server, site, Now.AddSeconds(1));
        await server.RunAsync();

        var push = server.Sender.Sent.Should().ContainSingle().Subject;
        push.Should().BeEquivalentTo(new Push
        {
            Kind = AppPushTokenKinds.Widget,
            Token = token.Token,
            Environment = "sandbox",
            AppId = AppId,
            Lifetime = TimeSpan.FromMinutes(10),
            CollapseId = "widgets",
        });
    }

    [Theory]
    [InlineData(12 * 60, 1)]
    [InlineData(12 * 60 + 1, 0)]
    [InlineData(3 * 60 * 60, 0)]
    public async Task Only_a_reading_that_is_current_gives_a_push(int ageInSeconds, int pushes)
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var server = NewServer();
        await StoreAsync(site, Now.AddSeconds(-ageInSeconds));

        // Asked for directly: the write would not ask for it, and the run decides alone when it was late.
        await server.AskAsync(site);
        (await server.RunAsync()).Should().Be(1);

        server.Sender.Sent.Should().HaveCount(pushes);
    }

    [Fact]
    public async Task A_reading_that_goes_stale_during_the_run_gives_no_further_push()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.OnSend = (_, _) =>
        {
            _clock.Advance(TimeSpan.FromSeconds(61));
            return Task.CompletedTask;
        };

        await UploadAsync(server, site, Now.AddMinutes(-11));
        await server.RunAsync();

        server.Sender.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task An_inactive_site_gives_no_push()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        await using (var conn = await database.OpenMigratorConnectionAsync())
            await conn.ExecuteAsync("UPDATE tenants SET is_active = false WHERE id = @id", ("id", site));
        var server = NewServer();

        await UploadAsync(server, site, Now);
        (await server.RunAsync()).Should().Be(0);

        server.Sender.Sent.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(EndsOfAccess))]
    public async Task Access_that_ended_gives_no_push(string end)
    {
        var site = await SeedSiteAsync();
        var ended = await SeedTokenAsync(site);
        var other = await SeedTokenAsync(site);
        var server = NewServer();
        await EndAsync(site, ended, end);

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Sender.Sent.Select(push => push.Token).Should().Equal(other.Token);
        (await RowAsync(site, ended.Id)).LastPushAt.Should().BeNull();
    }

    /// <summary>The list of the tokens is read once at the start of a run, so each send asks again.</summary>
    [Theory]
    [MemberData(nameof(EndsOfAccess))]
    public async Task Access_that_ends_during_the_run_gives_no_push(string end)
    {
        var site = await SeedSiteAsync();
        var first = await SeedTokenAsync(site);
        var second = await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.OnSend = (push, _) => EndAsync(site, push.Token == first.Token ? second : first, end);

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Sender.Sent.Should().ContainSingle();
    }

    public static TheoryData<string> EndsOfAccess =>
        ["membership removed", "membership ended", "membership paused", "permission gone", "account inactive",
            "grant revoked", "grant expired", "grant without glucose"];

    private async Task EndAsync(Guid site, Seeded token, string end)
    {
        await using var db = Context(site);
        var member = await db.TenantMembers.SingleAsync(m => m.SubjectId == token.Subject && m.TenantId == site);
        var grant = await db.OAuthGrants.SingleAsync(g => g.Id == token.Grant);
        switch (end)
        {
            case "membership removed": db.TenantMembers.Remove(member); break;
            case "membership ended": member.AccessEndsAt = Now.AddSeconds(-1); break;
            case "membership paused": member.PausedAt = Now; break;
            case "permission gone": member.DirectPermissions = [Scope.TreatmentsRead]; break;
            case "account inactive": (await db.Subjects.SingleAsync(s => s.Id == token.Subject)).IsActive = false; break;
            case "grant revoked": grant.RevokedAt = Now; break;
            case "grant expired": grant.ExpiresAt = Now.AddSeconds(-1); break;
            case "grant without glucose": grant.Scopes = [Scope.TreatmentsRead]; break;
            default: throw new ArgumentOutOfRangeException(nameof(end), end, null);
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Two_writes_at_once_on_two_servers_give_one_push()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var servers = new[] { NewServer(), NewServer() };

        await Task.WhenAll(servers.Select((server, i) => UploadAsync(server, site, Now.AddSeconds(i))));
        await Task.WhenAll(servers.Select(server => server.RunAsync()));
        await Task.WhenAll(servers.Select(server => server.RunAsync()));

        servers.Sum(server => server.Sender.Sent.Count).Should().Be(1);
    }

    /// <summary>A lease can end while its run still goes, so two runs of one site can overlap and only the claim holds them.</summary>
    [Fact]
    public async Task Claims_made_at_once_give_one_winner()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var server = NewServer();
        var target = (await SendableAsync(server, site)).Single();

        var won = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => server.InSiteAsync(site, services =>
            services.GetRequiredService<IAppPushTokenRepository>()
                .ClaimPushAsync(target, Now.AddSeconds(i), Now, Gap, default)))));

        won.Count(claimed => claimed).Should().Be(1);
    }

    [Fact]
    public async Task A_claim_for_the_same_or_an_older_reading_is_refused_also_after_the_gap()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var server = NewServer();
        var target = (await SendableAsync(server, site)).Single();
        var reading = Now;
        Task<bool> Claim(DateTime readingAt) => server.InSiteAsync(site, services =>
            services.GetRequiredService<IAppPushTokenRepository>().ClaimPushAsync(target, readingAt, Now, Gap, default));

        (await Claim(reading)).Should().BeTrue();
        _clock.Advance(Gap);
        (await Claim(reading)).Should().BeFalse();
        (await Claim(reading.AddSeconds(-1))).Should().BeFalse();
        (await Claim(reading.AddSeconds(1))).Should().BeTrue();
    }

    [Fact]
    public async Task A_token_that_was_replaced_after_the_list_was_read_is_not_claimed()
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var server = NewServer();
        var target = (await SendableAsync(server, site)).Single();
        await using (var db = Context(site))
        {
            var row = await db.AppPushTokens.SingleAsync(t => t.Id == token.Id);
            row.Token = new string('e', 64);
            row.TokenHash = CredentialHash.PushToken(row.Token);
            await db.SaveChangesAsync();
        }

        (await server.InSiteAsync(site, services => services.GetRequiredService<IAppPushTokenRepository>()
            .ClaimPushAsync(target, Now, Now, Gap, default))).Should().BeFalse();
    }

    [Fact]
    public async Task The_next_push_comes_after_the_minimum_gap_by_the_clock()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var server = NewServer();
        // The first push is for a reading that was late, so the times of the readings are further apart than the pushes.
        await UploadAsync(server, site, Now.AddMinutes(-11));
        await server.RunAsync();

        _clock.Advance(Gap - TimeSpan.FromSeconds(1));
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Should().ContainSingle();

        _clock.Advance(TimeSpan.FromSeconds(1));
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_minimum_gap_is_a_setting_and_counts_for_each_token()
    {
        var site = await SeedSiteAsync();
        var first = await SeedTokenAsync(site);
        var server = NewServer(gap: TimeSpan.FromMinutes(5));
        await UploadAsync(server, site, Now);
        await server.RunAsync();

        _clock.Advance(TimeSpan.FromMinutes(4));
        var second = await SeedTokenAsync(site);
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Select(push => push.Token).Should().Equal(first.Token, second.Token);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Select(push => push.Token).Should().Equal(first.Token, second.Token, first.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_token_that_moves_to_another_registration_keeps_its_gap(bool replaces)
    {
        var site = await SeedSiteAsync();
        var first = await SeedTokenAsync(site);
        var server = NewServer();
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Should().ContainSingle();

        var second = await SeedTokenAsync(site);
        var (outcome, _) = await server.InSiteAsync(site, services =>
            services.GetRequiredService<IAppPushTokenRepository>().RegisterAsync(
                new AppPushOwner(second.Subject, second.Grant), new AppPushSignIn(null, _clock.GetUtcNow()),
                new AppPushTokenWrite
                {
                    Kind = AppPushTokenKinds.Widget,
                    InstallId = "install",
                    Token = first.Token,
                    Environment = "sandbox",
                    AppId = AppId,
                },
                replaces ? second.Id : null, maxPerKind: 20));
        outcome.Should().Be(AppPushTokenOutcome.Registered);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Count(push => push.Token == first.Token).Should().Be(1);

        _clock.Advance(Gap);
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Count(push => push.Token == first.Token).Should().Be(2);
    }

    [Fact]
    public async Task A_reading_gives_one_push_however_short_the_gap_is()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var server = NewServer(gap: TimeSpan.Zero);
        await UploadAsync(server, site, Now);
        await server.RunAsync();

        _clock.Advance(TimeSpan.FromMinutes(1));
        await server.AskAsync(site);
        await server.RunAsync();

        server.Sender.Sent.Should().ContainSingle();
    }

    /// <summary>
    /// The same writes with other values, through every range and one with no usable value, give the same pushes at the same times.
    /// </summary>
    [Theory]
    [InlineData(110, 110, 110, 110)]
    [InlineData(110, 40, 400, 110)]
    [InlineData(400, 300, 60, 39)]
    [InlineData(110, 0, 0, 0)]
    public async Task The_glucose_value_changes_nothing(params int[] mgdl)
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var server = NewServer();
        List<int> pushesAfterEach = [];

        foreach (var value in mgdl)
        {
            await UploadAsync(server, site, Now, value);
            await server.RunAsync();
            pushesAfterEach.Add(server.Sender.Sent.Count);
            _clock.Advance(TimeSpan.FromMinutes(10));
        }

        pushesAfterEach.Should().Equal(1, 1, 1, 2);
    }

    [Fact]
    public async Task A_send_that_fails_uses_its_gap_and_does_not_stop_the_others()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.OnSend = (_, _) => throw new HttpRequestException("refused");

        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Should().HaveCount(2);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_send_that_hangs_is_left_after_its_time()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        await SeedTokenAsync(site);
        var server = NewServer();
        var calls = 0;
        // It ignores its token, as a client that is stuck does.
        server.Sender.OnSend = (_, _) => Interlocked.Increment(ref calls) == 1 ? new TaskCompletionSource().Task : Task.CompletedTask;

        await UploadAsync(server, site, Now);
        var run = server.RunAsync();
        await Eventually.UntilAsync("the first send", () => server.Sender.Sent.Count == 1);
        await Eventually.UntilAsync("the second send", () => server.Sender.Sent.Count == 2, eachStep: () => _clock.Advance(TimeSpan.FromSeconds(1)));
        await run;
    }

    [Fact]
    public async Task A_server_that_stops_between_the_claim_and_the_send_gives_no_push_for_that_gap_and_one_after_it()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var stopped = NewServer();
        await StoreAsync(site, Now);
        var target = (await SendableAsync(stopped, site)).Single();
        (await stopped.InSiteAsync(site, services => services.GetRequiredService<IAppPushTokenRepository>()
            .ClaimPushAsync(target, Now, Now, Gap, default))).Should().BeTrue();

        var next = NewServer();
        await next.AskAsync(site);
        await next.RunAsync();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await UploadAsync(next, site, Now);
        await next.RunAsync();
        next.Sender.Sent.Should().BeEmpty();

        _clock.Advance(Gap);
        await UploadAsync(next, site, Now);
        await next.RunAsync();
        next.Sender.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task The_pushes_of_a_site_with_many_tokens_are_spread()
    {
        var site = await SeedSiteAsync();
        for (var i = 0; i < 2 * WidgetPushJob.PushesPerRun + 1; i++)
            await SeedTokenAsync(site);
        var server = NewServer();

        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Should().HaveCount(WidgetPushJob.PushesPerRun);
        (await server.RunAsync()).Should().Be(0);

        _clock.Advance(WidgetPushJob.Pause);
        await server.RunAsync();
        server.Sender.Sent.Should().HaveCount(2 * WidgetPushJob.PushesPerRun);

        _clock.Advance(WidgetPushJob.Pause);
        await server.RunAsync();
        server.Sender.Sent.Select(push => push.Token).Should().OnlyHaveUniqueItems()
            .And.HaveCount(2 * WidgetPushJob.PushesPerRun + 1);

        _clock.Advance(WidgetPushJob.Pause);
        (await server.RunAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_push_goes_to_the_tokens_of_its_own_site()
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var other = await SeedSiteAsync();
        await SeedTokenAsync(other);
        await StoreAsync(other, Now);
        var server = NewServer();

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Sender.Sent.Select(push => push.Token).Should().Equal(token.Token);
    }

    [Fact]
    public async Task A_server_with_no_sender_asks_for_no_run()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var server = NewServer(canSend: false);

        await StoreAsync(site, Now);
        await server.AnnounceAsync(site, Reading(Now, 110));
        await server.Scheduler.EnrolAsync(default);

        server.Asked.Should().BeEmpty();
        (await server.RunAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_run_that_waits_from_before_the_sender_went_away_sends_nothing()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        await StoreAsync(site, Now);
        var server = NewServer(canSend: false);

        await server.AskAsync(site);
        (await server.RunAsync()).Should().Be(1);

        server.Sender.Sent.Should().BeEmpty();
        await using var db = Context(site);
        (await db.AppPushTokens.CountAsync(t => t.LastPushAt != null)).Should().Be(0);
    }

    [Fact]
    public async Task No_log_line_holds_a_token()
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.OnSend = (push, _) => throw new HttpRequestException($"https://push.example.org/3/device/{push.Token} refused");

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Logs.Logger.Warnings.Should().ContainSingle(line => line.Contains(token.Id.ToString()));
        server.Logs.Logger.Text.Should().NotContain(line => line.Contains(token.Token));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task A_dead_token_is_deleted_with_an_audit_row_that_does_not_show_it(int? secondsAfterRegistration)
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var kept = await SeedTokenAsync(site);
        var registeredAt = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var server = NewServer();
        server.Sender.OnSend = (push, _) =>
        {
            server.Sender.Answer = push.Token == token.Token
                ? new(AppPushOutcome.DeadToken,
                    secondsAfterRegistration is { } seconds ? registeredAt.AddSeconds(seconds) : null)
                : new(AppPushOutcome.Sent);
            return Task.CompletedTask;
        };

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        await using var db = Context(site);
        var left = await db.AppPushTokens.Select(t => t.Id).ToListAsync();
        if (secondsAfterRegistration == -1)
        {
            left.Should().BeEquivalentTo([token.Id, kept.Id], "the app registered the token again after Apple's time");
            return;
        }

        left.Should().Equal(kept.Id);
        var audit = await db.MutationAuditLog.SingleAsync(a => a.EntityType == "AppPushToken");
        (audit.EntityId, audit.Action).Should().Be((token.Id, "delete"));
        audit.ChangesJson.Should().NotContain(token.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dead_token_that_its_app_registered_or_replaced_while_the_push_was_under_way_stays(bool replaced)
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.Answer = new(AppPushOutcome.DeadToken);
        server.Sender.OnSend = async (_, _) =>
        {
            await using var db = Context(site);
            var row = await db.AppPushTokens.SingleAsync(t => t.Id == token.Id);
            if (replaced)
                (row.Token, row.TokenHash) = (new string('e', 64), CredentialHash.PushToken(new string('e', 64)));
            else
                row.LastRegisteredAt = Now.AddSeconds(1);
            await db.SaveChangesAsync();
        };

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Sender.Sent.Should().ContainSingle();
        (await RowAsync(site, token.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_push_that_failed_deletes_nothing()
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.Answer = new(AppPushOutcome.Failed, Detail: "Apple: 410 ExpiredToken");

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        (await RowAsync(site, token.Id)).LastPushAt.Should().Be(Now);
        server.Logs.Logger.Warnings.Should().ContainSingle(line => line.Contains("410 ExpiredToken"));
    }

    [Fact]
    public async Task When_the_service_took_no_push_for_now_the_gap_is_given_back_and_one_push_goes_out_later()
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        await SeedTokenAsync(site);
        var server = NewServer();
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        var first = await RowAsync(site, token.Id);
        _clock.Advance(Gap + TimeSpan.FromTicks(7));
        server.Sender.Answer = new(AppPushOutcome.TooMany);
        server.Sender.OnSend = (_, _) =>
        {
            server.Sender.Held = _clock.GetUtcNow().AddSeconds(40);
            return Task.CompletedTask;
        };

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Sender.Sent.Should().HaveCount(3, "the second widget is not tried");
        var back = await RowAsync(site, token.Id);
        (back.LastPushAt, back.LastPushedReadingAt).Should().Be((first.LastPushAt, first.LastPushedReadingAt));

        _clock.Advance(TimeSpan.FromSeconds(39));
        (await server.RunAsync()).Should().Be(0, "the run waits as long as the service asked");
        server.Sender.Answer = new(AppPushOutcome.Sent);
        server.Sender.OnSend = null;
        _clock.Advance(TimeSpan.FromSeconds(1));
        await server.RunAsync();
        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Skip(3).Select(push => push.Token).Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    [Fact]
    public async Task While_the_sender_is_held_no_gap_is_used_and_a_reading_that_goes_stale_ends_the_wait()
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.Held = _clock.GetUtcNow().AddMinutes(1);

        await UploadAsync(server, site, Now);
        await server.RunAsync();
        server.Sender.Sent.Should().BeEmpty();
        (await RowAsync(site, token.Id)).LastPushAt.Should().BeNull();

        _clock.Advance(TimeSpan.FromMinutes(13));
        server.Sender.Held = _clock.GetUtcNow().AddMinutes(1);
        (await server.RunAsync()).Should().Be(1);
        _clock.Advance(TimeSpan.FromMinutes(5));
        (await server.RunAsync()).Should().Be(0);
        server.Sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Tokens_that_wait_for_one_of_Apples_services_do_not_stop_those_of_the_other()
    {
        var site = await SeedSiteAsync();
        for (var i = 0; i < WidgetPushJob.PushesPerRun; i++)
            await SeedTokenAsync(site);
        var other = await SeedTokenAsync(site, "production");
        var server = NewServer();
        server.Sender.HeldIn["sandbox"] = _clock.GetUtcNow().AddMinutes(1);

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Sender.Sent.Select(push => push.Token).Should().Equal(other.Token);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await server.RunAsync();
        server.Sender.Sent.Should().HaveCount(1 + WidgetPushJob.PushesPerRun);
    }

    /// <summary>Apple calls a token bad in the environment that is not its own, and gives no time.</summary>
    [Fact]
    public async Task A_token_whose_app_corrected_its_environment_after_the_list_was_read_is_not_pushed_or_deleted()
    {
        var site = await SeedSiteAsync();
        await SeedTokenAsync(site);
        var corrected = await SeedTokenAsync(site);
        var server = NewServer();
        server.Sender.OnSend = async (push, _) =>
        {
            if (push.Token == corrected.Token)
                server.Sender.Answer = new(AppPushOutcome.DeadToken);
            await using var db = Context(site);
            var row = await db.AppPushTokens.SingleAsync(t => t.Id == corrected.Id);
            (row.Environment, row.LastRegisteredAt) = ("production", Now);
            await db.SaveChangesAsync();
            _clock.Advance(TimeSpan.FromSeconds(1));
        };

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        server.Sender.Sent.Should().ContainSingle();
        (await RowAsync(site, corrected.Id)).LastPushAt.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_claim_itself_is_given_back(bool ownClaim)
    {
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var server = NewServer();
        var target = (await SendableAsync(server, site)).Single();
        var claimedAt = Now;
        await server.InSiteAsync(site, async services =>
        {
            var tokens = services.GetRequiredService<IAppPushTokenRepository>();
            await tokens.ClaimPushAsync(target, claimedAt, claimedAt, Gap, default);
            await tokens.GiveBackPushAsync(target, claimedAt, ownClaim ? claimedAt : claimedAt.AddSeconds(-1), default);
            return true;
        });

        (await RowAsync(site, token.Id)).LastPushAt.Should().Be(ownClaim ? null : claimedAt);
    }

    [Fact]
    public async Task Through_the_real_push_service_a_widget_is_pushed_and_a_dead_token_goes_away()
    {
        await using var service = await RunningPushService.WithAppleAsync(_clock);
        var site = await SeedSiteAsync();
        var token = await SeedTokenAsync(site);
        var dead = await SeedTokenAsync(site);
        service.Apple.Answer = push => Task.FromResult(push.Path.EndsWith(dead.Token)
            ? AppleAnswer.Refusal(410, "Unregistered", timestamp: _clock.GetUtcNow())
            : null);
        var server = NewServer(sender: PushServiceSenderTests.SenderTo(
            await service.StartAsync(service.Settings(("Push:Apple:AppIds:0", AppId))), service.CallerKey, _clock));

        await UploadAsync(server, site, Now);
        await server.RunAsync();

        service.Apple.Received.Select(push => push.Path).Should()
            .BeEquivalentTo($"/3/device/{token.Token}", $"/3/device/{dead.Token}");
        await using var db = Context(site);
        (await db.AppPushTokens.Select(t => t.Id).ToListAsync()).Should().Equal(token.Id);
        server.Logs.Logger.Text.Concat(service.Logs.Logger.Text).Should()
            .NotContain(line => line.Contains(token.Token) || line.Contains(dead.Token) || line.Contains(service.CallerKey));
    }

    private sealed record Seeded(Guid Id, Guid Subject, Guid Grant, string Token);

    private NocturneDbContext Context(Guid site) => TestContexts.Context(database.AppConnectionString, site);

    private async Task<Guid> SeedSiteAsync()
    {
        var site = Guid.CreateVersion7();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, site);
        return site;
    }

    /// <summary>A widget token of a person of its own, who may read glucose and is signed in to the app.</summary>
    private async Task<Seeded> SeedTokenAsync(Guid site, string environment = "sandbox")
    {
        var token = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var seeded = new Seeded(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), token);
        var client = Guid.CreateVersion7();
        await using var db = Context(site);
        db.Subjects.Add(new SubjectEntity { Id = seeded.Subject, Name = "follower" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = site,
            SubjectId = seeded.Subject,
            DirectPermissions = [Scope.GlucoseRead],
        });
        db.OAuthClients.Add(new OAuthClientEntity { Id = client, ClientId = $"app-{client:N}", RedirectUris = "[]" });
        db.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = seeded.Grant,
            ClientEntityId = client,
            SubjectId = seeded.Subject,
            GrantType = OAuthGrantTypes.App,
            Scopes = [Scope.GlucoseRead],
        });
        db.OAuthRefreshTokens.Add(new OAuthRefreshTokenEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = site,
            GrantId = seeded.Grant,
            TokenHash = $"{Guid.NewGuid():N}",
            IssuedAt = Now,
            ExpiresAt = Now.AddDays(30),
        });
        db.AppPushTokens.Add(new AppPushTokenEntity
        {
            Id = seeded.Id,
            TenantId = site,
            SubjectId = seeded.Subject,
            GrantId = seeded.Grant,
            Kind = AppPushTokenKinds.Widget,
            InstallId = "install",
            Token = token,
            TokenHash = CredentialHash.PushToken(token),
            Environment = environment,
            AppId = AppId,
            CreatedAt = Now,
            LastRegisteredAt = Now,
        });
        await db.SaveChangesAsync();
        return seeded;
    }

    private async Task<AppPushTokenEntity> RowAsync(Guid site, Guid id)
    {
        await using var db = Context(site);
        return await db.AppPushTokens.AsNoTracking().SingleAsync(t => t.Id == id);
    }

    private async Task StoreAsync(Guid site, DateTime at, double mgdl = 110)
    {
        await using var db = Context(site);
        db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = site, Timestamp = at, Mgdl = mgdl });
        await db.SaveChangesAsync();
    }

    private static SensorGlucose Reading(DateTime at, double mgdl) =>
        new() { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = mgdl };

    private async Task UploadAsync(Server server, Guid site, DateTime at, double mgdl = 110)
    {
        await StoreAsync(site, at, mgdl);
        await server.AnnounceAsync(site, Reading(at, mgdl));
        await server.AskedAsync(site);
    }

    private static Task<IReadOnlyList<AppPushTarget>> SendableAsync(Server server, Guid site) =>
        server.InSiteAsync(site, services =>
            services.GetRequiredService<AppPushTokens>().GetSendableAsync(AppPushTokenKinds.Widget, default));

    private Server NewServer(TimeSpan? gap = null, bool canSend = true, IAppPushSender? sender = null)
    {
        var server = new Server(database.AppConnectionString, _clock, gap ?? Gap, canSend, sender);
        _servers.Add(server);
        return server;
    }

    private sealed class Server : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly TimeProvider _clock;
        private readonly WidgetPushRequests _requests;
        private readonly IAppPushSender _sender;

        public Server(string connectionString, TimeProvider clock, TimeSpan gap, bool canSend, IAppPushSender? sender)
        {
            _clock = clock;
            Sender = new RecordingSender { CanSend = canSend };
            _sender = sender ?? Sender;
            var services = new ServiceCollection();
            services.AddMetrics();
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
            services.AddDbContextFactory<NocturneDbContext>(o => o.UseTenantInterceptor(connectionString));
            services.AddScoped<IAuditContext, AuditContext>();
            services.AddScoped<ITenantAccessor, HttpContextTenantAccessor>();
            services.AddDataServices();
            services.AddSingleton(AccountLinkRoutes.Off);
            services.AddSingleton(clock);
            services.AddTransient<IJobLedger, JobLedgerRepository>();
            services.AddSingleton(Mock.Of<IOAuthTokenRevocationCache>());
            services.AddScoped<ISensorGlucoseRepository, SensorGlucoseRepository>();
            services.AddSingleton(Mock.Of<IDemoModeService>());
            services.AddScoped<DemoReadScope>();
            services.AddSingleton(Mock.Of<IPrimaryCgm>());
            services.AddScoped<ICanonicalGlucoseService, CanonicalGlucoseService>();
            services.AddScoped<GrantAccess>();
            services.AddScoped<AppPushTokens>();
            services.AddSingleton(_sender);
            services.Configure<AppPushOptions>(options =>
            {
                options.AllowedAppIds = [AppId];
                options.MinimumGap = gap;
            });
            services.AddSingleton<WidgetPushJob>();
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

            var ledger = _provider.GetRequiredService<IJobLedger>();
            Scheduler = new JobScheduler(
                [_provider.GetRequiredService<WidgetPushJob>()], ledger, _provider, clock,
                new JobMetrics(_provider.GetRequiredService<IMeterFactory>()),
                Options.Create(new JobSchedulerOptions()), _provider.GetRequiredService<ILogger<JobScheduler>>());

            var asking = new Mock<IJobLedger>();
            asking.Setup(l => l.RequestAsync(WidgetPushJob.JobName, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(async (string job, Guid? site, CancellationToken ct) =>
                {
                    await ledger.RequestAsync(job, site, ct);
                    Asked.Enqueue(site!.Value);
                });
            _requests = new WidgetPushRequests(asking.Object, clock, NullLogger<WidgetPushRequests>.Instance);
            _requests.StartAsync(default).GetAwaiter().GetResult();
        }

        public RecordingSender Sender { get; }

        public JobScheduler Scheduler { get; }

        public ListLoggerProvider Logs { get; } = new();

        public ConcurrentQueue<Guid> Asked { get; } = new();

        private int _announced;

        public async Task AnnounceAsync(Guid site, SensorGlucose reading)
        {
            var tenant = new HttpContextTenantAccessor();
            tenant.SetTenant(Site(site));
            _announced = Asked.Count;
            await new WidgetPushSubscriber(tenant, _sender, _requests, _clock, NullLogger<WidgetPushSubscriber>.Instance)
                .OnChangedAsync(RecordsChanged.Of(WriteOrigin.Live, created: [reading]), default);
        }

        /// <summary>Waits until the last <see cref="AnnounceAsync"/> is in the ledger.</summary>
        public Task AskedAsync(Guid site) =>
            Eventually.UntilAsync($"the run of site {site} to be requested", () => Asked.Count > _announced);

        public Task AskAsync(Guid site) =>
            _provider.GetRequiredService<IJobLedger>().RequestAsync(WidgetPushJob.JobName, site, default);

        /// <summary>The number of runs that were due and ran.</summary>
        public async Task<int> RunAsync()
        {
            var started = await Scheduler.PollAsync(default);
            await Scheduler.DrainAsync();
            // A run that fails sends nothing too.
            Logs.Logger.Described.Where(line => line.Contains("Scheduled job")).Should().BeEmpty();
            return started;
        }

        public async Task<T> InSiteAsync<T>(Guid site, Func<IServiceProvider, Task<T>> read)
        {
            await using var scope = _provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(Site(site));
            return await read(scope.ServiceProvider);
        }

        private static TenantContext Site(Guid id) => new(id, $"tenant-{id:N}", "Test", IsActive: true, IsDemo: false);

        public async ValueTask DisposeAsync()
        {
            await _requests.StopAsync(default);
            _requests.Dispose();
            await _provider.DisposeAsync();
        }
    }

    private sealed class RecordingSender : IAppPushSender
    {
        private readonly ConcurrentQueue<Push> _sent = new();

        public bool CanSend { get; init; }

        /// <summary>For the environment of each token that a test seeds, unless it is in <see cref="HeldIn"/>.</summary>
        public DateTimeOffset? Held { get; set; }

        public Dictionary<string, DateTimeOffset> HeldIn { get; } = [];

        public DateTimeOffset? HeldUntil(string environment) =>
            HeldIn.TryGetValue(environment, out var until) ? until : Held;

        public Func<Push, CancellationToken, Task>? OnSend { get; set; }

        /// <summary>What <see cref="SendAsync"/> says after <see cref="OnSend"/>.</summary>
        public AppPushResult Answer { get; set; } = new(AppPushOutcome.Sent);

        public IReadOnlyCollection<Push> Sent => _sent;

        public async Task<AppPushResult> SendAsync(Push push, CancellationToken ct)
        {
            _sent.Enqueue(push);
            await (OnSend?.Invoke(push, ct) ?? Task.CompletedTask);
            return Answer;
        }
    }
}
