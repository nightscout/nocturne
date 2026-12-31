using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LiveActivities;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Services.Push.Contracts;
using Nocturne.Services.Push.Tests;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Push = Nocturne.API.Services.AppPush.AppPush;

namespace Nocturne.API.Tests.Services.AppPush;

/// <summary>
/// What the phones with a Live Activity get, over a migrated PostgreSQL under the runtime role and Row Level Security. The
/// tokens come in through the same registration as those of an app.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class LiveActivityPushJobPostgresTests(LiveActivityPushJobPostgresTests.Database database)
    : IClassFixture<LiveActivityPushJobPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("live_activity_push");

    private const string AppId = "org.example.phone";
    private const string Install = "phone-1";
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly List<AppPushServer> _servers = [];
    private readonly SummaryReads _reads = new();
    private readonly Mock<ITenantGlucoseUnits> _siteUnits = new();

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public async Task InitializeAsync()
    {
        _siteUnits.Setup(u => u.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync("mg/dl");
        await using var conn = await database.OpenMigratorConnectionAsync();
        await conn.ExecuteAsync("TRUNCATE job_ledger; TRUNCATE tenants CASCADE;");
    }

    public async Task DisposeAsync()
    {
        foreach (var server in _servers)
            await server.DisposeAsync();
    }

    /// <summary>
    /// The whole way through the real push service to the fake Apple server. The app of the phone does what a real one does:
    /// it registers the token of each activity that starts.
    /// </summary>
    [Fact]
    public async Task A_day_of_readings_arrives_through_restarts_and_nothing_after_it_is_turned_off()
    {
        await using var service = await RunningPushService.WithAppleAsync(_clock);
        var url = await service.StartAsync(service.Settings(("Push:Apple:AppIds:0", AppId)));
        AppPushServer Restarted() => NewServer(PushServiceSenderTests.SenderTo(url, service.CallerKey, _clock));
        var server = Restarted();
        var site = await SeedSiteAsync();
        var person = await SeedPersonAsync(site);
        var startToken = await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityStart);
        Dictionary<string, DateTimeOffset> activities = [];
        async Task AppStartsAsync() => activities.Add(
            await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityUpdate), _clock.GetUtcNow());
        await AppStartsAsync();

        // The first renewal is refused, so the phone has to hear of it.
        var refusals = 1;
        service.Apple.Answer = push => Task.FromResult(
            push.Path.EndsWith(startToken) && refusals-- > 0 ? AppleAnswer.Refusal(400, "BadMessageId") : null);
        List<long> readings = [];
        var seen = 0;
        for (var i = 0; i < 24 * 12; i++)
        {
            // The server restarts too, at a time that meets no renewal and once while one is under way.
            if (i is 40 or 86)
                server = Restarted();
            await StoreAsync(site, Now, 7000 + i);
            readings.Add(_clock.GetUtcNow().ToUnixTimeMilliseconds());
            await server.AskAsync(site);
            await server.RunAsync();
            var got = service.Apple.Received;
            var started = got.Skip(seen).Count(push => push.Path.EndsWith(startToken));
            seen = got.Count;
            if (started > 0 && refusals < 0)
                await AppStartsAsync();
            _clock.Advance(TimeSpan.FromMinutes(5));
        }

        var pushes = service.Apple.Received.Select(push => (Token: push.Path.Split('/')[^1], Aps: JsonNode.Parse(push.Body)!["aps"]!)).ToList();
        var updates = pushes.Where(push => push.Token != startToken).ToList();
        updates.Select(push => push.Aps["content-state"]!["mills"]!.GetValue<long>()).Should().Equal(readings, "each reading is shown once");
        updates.Select(push => push.Aps["content-state"]!["value"]!.GetValue<double>()).Should()
            .Equal(Enumerable.Range(7000, readings.Count).Select(value => (double)value));
        updates.Should().OnlyContain(push => push.Aps["event"]!.GetValue<string>() == "update");
        updates.Should().OnlyContain(push => push.Aps["stale-date"]!.GetValue<long>()
            == push.Aps["content-state"]!["mills"]!.GetValue<long>() / 1000 + 12 * 60);
        activities.Should().HaveCount(4, "each lasts some 7 hours");
        activities.Values.Zip(activities.Values.Skip(1), (one, next) => next - one).Should()
            .OnlyContain(run => run >= LiveActivityTiming.RenewAfter && run < LiveActivityTiming.LongestRun);
        foreach (var (token, at) in activities)
        {
            updates.Where(push => push.Token == token).Select(push => push.Aps["timestamp"]!.GetValue<long>() - at.ToUnixTimeSeconds())
                .Should().NotBeEmpty().And.OnlyContain(age => age >= 0 && age < 8 * 3600);
        }

        updates.Count(push => push.Aps["content-state"]!["renewalFailed"]!.GetValue<bool>()).Should()
            .Be(6, "from the update after the refused start until there is a new activity, half an hour later");
        pushes.Where(push => push.Token == startToken).Should().HaveCount(4)
            .And.OnlyContain(push => push.Aps["event"]!.GetValue<string>() == "start");

        await TurnOffAsync(server, site, person);
        var before = service.Apple.Received.Count;
        for (var i = 0; i < 12; i++)
        {
            await StoreAsync(site, Now, 7000);
            await server.AskAsync(site);
            await server.RunAsync();
            _clock.Advance(TimeSpan.FromMinutes(5));
        }

        service.Apple.Received.Should().HaveCount(before);
        var lines = _servers.SelectMany(s => s.Logs.Logger.Text).Concat(service.Logs.Logger.Text).ToList();
        lines.Should().NotBeEmpty().And.NotContain(line =>
            line.Contains("content-state") || line.Contains(startToken) || activities.Keys.Any(line.Contains)
            || ValueOfTheDay().IsMatch(line) || readings.Any(mills => line.Contains($"{mills}")));
    }

    /// <summary>One of the values 7000 to 7287 that stands alone, and not in an id, a time or a longer number.</summary>
    [GeneratedRegex(@"(?<![\w.:-])7[012]\d\d(?:\.0)?(?![\w:-]|\.\d)")]
    private static partial Regex ValueOfTheDay();

    [Theory]
    [InlineData("throws")]
    [InlineData("refused")]
    [InlineData("failed")]
    public async Task No_log_line_holds_the_reading_whatever_becomes_of_the_push(string ends)
    {
        var (server, site, _) = await PhoneAsync();
        server.Sender.OnSend = (push, _) => ends == "throws"
            ? throw new InvalidOperationException($"could not send {push.LiveActivity!.Reading.Value} {push.LiveActivity.Reading.Mills} to {push.Token}")
            : Task.CompletedTask;
        server.Sender.Answer = new(ends == "refused" ? AppPushOutcome.Refused : AppPushOutcome.Failed, Detail: "Apple: 400 BadTopic");

        await UploadAsync(server, site, 9876);

        var push = server.Sender.Sent.Should().ContainSingle().Subject;
        server.Logs.Logger.Warnings.Should().ContainSingle(line => line.Contains("liveActivity push"));
        server.Logs.Logger.Text.Should().NotContain(line =>
            line.Contains("9876") && !line.Contains("-9876") || line.Contains($"{push.LiveActivity!.Reading.Mills}") || line.Contains(push.Token));
    }

    [Fact]
    public async Task An_update_holds_the_reading_and_the_time_it_gets_old_and_no_more()
    {
        var (server, site, phone) = await PhoneAsync();
        _reads.Status = GlucoseStatus.High;
        _reads.Delta = -0.3;
        _clock.Advance(TimeSpan.FromMinutes(2));
        await StoreAsync(site, Now.AddMinutes(-2), 187.4);
        await server.AskAsync(site);
        await server.RunAsync();

        server.Sender.Sent.Should().ContainSingle().Which.Should().BeEquivalentTo(new Push
        {
            Kind = PushKinds.LiveActivity,
            Token = phone.Update,
            Environment = "sandbox",
            AppId = AppId,
            Lifetime = TimeSpan.FromMinutes(10),
            LiveActivity = new LiveActivityPush
            {
                Event = LiveActivityEvents.Update,
                StaleAtMills = Now.AddMinutes(10).ToMills(),
                Reading = new PushedReading
                {
                    Value = 187,
                    Unit = "mg/dL",
                    Range = "High",
                    Arrow = "Flat",
                    Change = 0,
                    Mills = Now.AddMinutes(-2).ToMills(),
                },
            },
        });
        double.IsNegative(server.Sender.Sent.Single().LiveActivity!.Reading.Change!.Value).Should().BeFalse("nobody reads a minus zero");
    }

    [Fact]
    public async Task Each_person_gets_their_own_unit()
    {
        var (server, site, one) = await PhoneAsync();
        var other = await SeedPersonAsync(site, """{"glucoseUnits":"mmol"}""");
        var token = await RegisterAsync(server, site, other, AppPushTokenKinds.LiveActivityUpdate);
        _reads.Delta = 9;
        _reads.Outside = SensorRangeSide.Below;

        await UploadAsync(server, site, 100);

        server.Sender.Sent.ToDictionary(push => push.Token, push =>
                (push.LiveActivity!.Reading.Value, push.LiveActivity.Reading.Unit, push.LiveActivity.Reading.Change, push.LiveActivity.Reading.OutsideSensorRange))
            .Should().BeEquivalentTo(new Dictionary<string, (double, string, double?, string?)>
            {
                [one.Update] = (100, "mg/dL", 9, "Below"),
                [token] = (5.5, "mmol/L", 0.5, "Below"),
            });
    }

    /// <summary>The words of a push are a list of the push service, which refuses any other.</summary>
    [Fact]
    public void The_push_service_knows_each_word_that_a_reading_can_have()
    {
        LiveActivityWords.Arrows.Should().BeEquivalentTo(Enum.GetNames<Direction>());
        LiveActivityWords.Ranges.Should().BeEquivalentTo(Enum.GetNames<GlucoseStatus>().Except([nameof(GlucoseStatus.Stale)]));
        LiveActivityWords.SensorSides.Should().BeEquivalentTo(Enum.GetNames<SensorRangeSide>());
    }

    [Fact]
    public async Task The_same_reading_goes_out_again_after_five_minutes_until_it_is_old()
    {
        var (server, site, _) = await PhoneAsync();
        await UploadAsync(server, site, 110);

        List<double> minutes = [];
        for (var minute = 1; minute <= 20; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            var before = server.Sender.Sent.Count;
            await server.RunAsync();
            if (server.Sender.Sent.Count > before)
                minutes.Add(minute);
        }

        minutes.Should().Equal(5, 10);
        server.Sender.Sent.Select(push => push.LiveActivity!.IsRepeat).Should().Equal(false, true, true);
        (await server.RunAsync()).Should().Be(0, "a run comes back only while the reading is current");
    }

    [Fact]
    public async Task An_old_reading_is_not_sent_and_starts_nothing()
    {
        var (server, site, _) = await PhoneAsync();
        _clock.Advance(TimeSpan.FromHours(9));
        await StoreAsync(site, Now.AddMinutes(-12).AddSeconds(-1), 110);

        await server.AskAsync(site);
        await server.RunAsync();

        server.Sender.Sent.Should().BeEmpty();
    }

    /// <summary>The phone still shows an older one, so the push is as urgent as the first try.</summary>
    [Theory]
    [InlineData(AppPushOutcome.Refused)]
    [InlineData(AppPushOutcome.Failed)]
    public async Task A_reading_that_did_not_arrive_is_no_repeat(AppPushOutcome outcome)
    {
        var (server, site, _) = await PhoneAsync();
        server.Sender.Answer = new(outcome);
        await UploadAsync(server, site, 110);
        server.Sender.Answer = new(AppPushOutcome.Sent);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await server.RunAsync();

        server.Sender.Sent.Select(push => push.LiveActivity!.IsRepeat).Should().Equal(false, false);
    }

    [Theory]
    [InlineData(AppPushOutcome.Refused, 5)]
    [InlineData(AppPushOutcome.Failed, 1)]
    public async Task After_a_refusal_the_phone_waits_and_after_no_answer_the_next_run_tries(AppPushOutcome outcome, int minutes)
    {
        var (server, site, _) = await PhoneAsync();
        server.Sender.Answer = new(outcome);
        await UploadAsync(server, site, 110);
        server.Sender.Answer = new(AppPushOutcome.Sent);

        for (var minute = 1; minute <= minutes; minute++)
        {
            server.Sender.Sent.Should().ContainSingle();
            _clock.Advance(TimeSpan.FromMinutes(1));
            await UploadAsync(server, site, 110 + minute);
        }

        server.Sender.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_push_that_the_service_took_no_request_for_goes_out_when_the_wait_ends()
    {
        var (server, site, _) = await PhoneAsync();
        server.Sender.Answer = new(AppPushOutcome.TooMany);
        server.Sender.OnSend = (_, _) =>
        {
            server.Sender.Held = _clock.GetUtcNow().AddSeconds(20);
            return Task.CompletedTask;
        };
        await UploadAsync(server, site, 110);
        (server.Sender.Answer, server.Sender.OnSend) = (new(AppPushOutcome.Sent), null);

        _clock.Advance(TimeSpan.FromSeconds(20));
        await server.RunAsync();

        server.Sender.Sent.Should().HaveCount(2).And.OnlyContain(push => !push.LiveActivity!.IsRepeat);
    }

    [Fact]
    public async Task A_server_that_stops_after_the_claim_does_not_lose_the_reading()
    {
        var (server, site, _) = await PhoneAsync();
        await StoreAsync(site, Now, 110);
        var target = (await SendableAsync(server, site)).Single(t => t.Kind == AppPushTokenKinds.LiveActivityUpdate);
        (await server.InSiteAsync(site, services => services.GetRequiredService<IAppPushTokenRepository>()
            .ClaimPushAsync(target, Now, Now, default))).Should().BeTrue();

        await server.AskAsync(site);
        await server.RunAsync();

        server.Sender.Sent.Should().ContainSingle().Which.LiveActivity!.IsRepeat.Should().BeFalse();
    }

    [Fact]
    public async Task A_claim_that_another_run_made_meanwhile_is_not_made_again()
    {
        var (first, site, _) = await PhoneAsync();
        var second = NewServer();
        await StoreAsync(site, Now, 110);
        // The second run reads the same tokens while the first one still has to send.
        var target = (await SendableAsync(second, site)).Single(t => t.Kind == AppPushTokenKinds.LiveActivityUpdate);
        await first.AskAsync(site);
        await first.RunAsync();

        (await second.InSiteAsync(site, services => services.GetRequiredService<IAppPushTokenRepository>()
            .ClaimPushAsync(target, Now, Now, default))).Should().BeFalse();
        first.Sender.Sent.Should().ContainSingle();
    }

    /// <summary>The reading is read before the last look at the tokens, so the end comes between the two.</summary>
    [Theory]
    [InlineData("turned off")]
    [InlineData("membership removed")]
    [InlineData("permission gone")]
    [InlineData("grant revoked")]
    [InlineData("limited to 24 hours")]
    public async Task What_ends_after_the_job_read_the_reading_stops_the_push(string end)
    {
        var (server, site, phone) = await PhoneAsync();
        _reads.OnRead = () => EndAsync(server, site, phone.Person, end);

        await UploadAsync(server, site, 110);

        _reads.Seen.Should().NotBeEmpty();
        server.Sender.Sent.Should().BeEmpty();
    }

    /// <summary>The first phone is under way when the second one is turned off. Its token was read long before.</summary>
    [Fact]
    public async Task Turning_it_off_stops_a_push_that_a_job_has_read_already()
    {
        var (server, site, one) = await PhoneAsync();
        var second = await SeedPersonAsync(site);
        var token = await RegisterAsync(server, site, second, AppPushTokenKinds.LiveActivityUpdate);
        server.Sender.OnSend = (push, _) => TurnOffAsync(server, site, push.Token == token ? one.Person : second);

        await UploadAsync(server, site, 110);

        server.Sender.Sent.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task The_reading_is_read_as_the_person_reads_it(bool grantLimited, bool memberLimited, bool clamped)
    {
        // Row Level Security counts the 24 hours on the clock of the database.
        _clock.SetUtcNow(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var (server, site, phone) = await PhoneAsync();
        await using (var db = Context(site))
        {
            (await db.OAuthGrants.SingleAsync(g => g.Id == phone.Person.GrantId)).LimitTo24Hours = grantLimited;
            (await db.TenantMembers.SingleAsync(m => m.SubjectId == phone.Person.SubjectId)).LimitTo24Hours = memberLimited;
            await db.SaveChangesAsync();
        }

        await UploadAsync(server, site, 110);

        _reads.Seen.Should().Equal((clamped, false));
        server.Sender.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task Only_who_may_read_therapy_settings_gets_a_range_that_comes_from_them()
    {
        var (server, site, _) = await PhoneAsync();
        var therapist = await SeedPersonAsync(site, scopes: [Scope.GlucoseRead, Scope.TherapyRead]);
        await RegisterAsync(server, site, therapist, AppPushTokenKinds.LiveActivityUpdate);
        var third = await SeedPersonAsync(site);
        await RegisterAsync(server, site, third, AppPushTokenKinds.LiveActivityUpdate);

        await UploadAsync(server, site, 110);

        _reads.Seen.Should().BeEquivalentTo([(false, false), (false, true)], "those who read alike share one read");
        server.Sender.Sent.Should().HaveCount(3);
    }

    [Fact]
    public async Task Without_an_activity_the_server_starts_one_but_leaves_the_app_half_an_hour_after_it_is_turned_on()
    {
        var server = NewServer();
        var site = await SeedSiteAsync();
        var start = await RegisterAsync(server, site, await SeedPersonAsync(site), AppPushTokenKinds.LiveActivityStart);
        await UploadAsync(server, site, 110);
        server.Sender.Sent.Should().BeEmpty();

        List<int> minutes = [];
        for (var minute = 5; minute <= 95; minute += 5)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            // Whatever Apple says, or if it says nothing, the next try waits.
            server.Sender.Answer = new(minutes.Count == 0 ? AppPushOutcome.Failed : AppPushOutcome.Refused);
            var before = server.Sender.Sent.Count;
            await UploadAsync(server, site, 110);
            if (server.Sender.Sent.Count > before)
                minutes.Add(minute);
        }

        minutes.Should().Equal(30, 60, 90);
        server.Sender.Sent.Should().OnlyContain(push => push.Token == start && push.LiveActivity!.Event == "start");
    }

    /// <summary>Readings every 5 minutes for <paramref name="time"/>, and after how many minutes a start went out.</summary>
    private async Task<List<int>> StartsDuringAsync(AppPushServer server, Guid site, TimeSpan time)
    {
        List<int> minutes = [];
        for (var minute = 5; minute <= time.TotalMinutes; minute += 5)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            var before = server.Sender.Sent.Count;
            await UploadAsync(server, site, 110);
            if (server.Sender.Sent.Skip(before).Any(push => push.LiveActivity!.Event == LiveActivityEvents.Start))
                minutes.Add(minute);
        }

        return minutes;
    }

    /// <summary>Apple calls the token of the activity dead at the next push, since <paramref name="since"/> if it says so.</summary>
    private async Task EndsAsync(AppPushServer server, Guid site, Phone phone, DateTimeOffset? since = null)
    {
        server.Sender.OnSend = (push, _) =>
        {
            server.Sender.Answer = push.Token == phone.Update ? new(AppPushOutcome.DeadToken, since) : new(AppPushOutcome.Sent);
            return Task.CompletedTask;
        };
        await UploadAsync(server, site, 110);
        (server.Sender.Answer, server.Sender.OnSend) = (new(AppPushOutcome.Sent), null);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(180)]
    [InlineData(415)]
    public async Task An_activity_that_is_swiped_away_stays_away_until_the_person_opens_the_app(int minutes)
    {
        var (server, site, phone) = await PhoneAsync();
        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(minutes))).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await EndsAsync(server, site, phone);

        // Another server knows it too.
        var other = NewServer();
        (await StartsDuringAsync(other, site, TimeSpan.FromHours(9))).Should().BeEmpty();
        other.Sender.Sent.Should().BeEmpty();

        // The start token is the one it was, and the app has the time to start an activity itself.
        await RegisterAsync(other, site, phone.Person, AppPushTokenKinds.LiveActivityStart, phone.Start);
        (await StartsDuringAsync(other, site, TimeSpan.FromMinutes(40))).Should().Equal(30);
    }

    [Fact]
    public async Task A_new_activity_of_the_app_ends_the_dismissal_and_is_renewed_again()
    {
        var (server, site, phone) = await PhoneAsync();
        _clock.Advance(TimeSpan.FromHours(2));
        await EndsAsync(server, site, phone);
        _clock.Advance(TimeSpan.FromHours(2));
        var next = await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityUpdate);

        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(425))).Should().Equal(420);

        server.Sender.Sent.Skip(1).First().Token.Should().Be(next);
    }

    [Theory]
    [InlineData(464, false)]
    [InlineData(465, true)]
    public async Task An_activity_that_Apple_ended_at_its_limit_is_followed_by_a_new_one(int endedAfterMinutes, bool starts)
    {
        var (server, site, phone) = await PhoneAsync();
        var ended = _clock.GetUtcNow().AddMinutes(endedAfterMinutes);
        // Every start is refused before, so the running activity is the first one still.
        server.Sender.Answer = new(AppPushOutcome.Refused);
        await StartsDuringAsync(server, site, TimeSpan.FromMinutes(460));
        _clock.Advance(TimeSpan.FromMinutes(10));

        await EndsAsync(server, site, phone, ended);

        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(40))).Any().Should().Be(starts);
    }

    /// <summary>A sensor change or an uploader that is off. Nothing asks Apple until a reading comes again.</summary>
    [Theory]
    [InlineData(190, false, true)]
    [InlineData(190, true, true)]
    [InlineData(480, false, false)]
    public async Task A_swipe_during_a_gap_in_the_readings_that_lasts_past_the_limit_counts(
        int endedAfterMinutes, bool firstPushFails, bool dismissed)
    {
        var (server, site, phone) = await PhoneAsync();
        var ended = _clock.GetUtcNow().AddMinutes(endedAfterMinutes);
        await StartsDuringAsync(server, site, TimeSpan.FromHours(3));
        _clock.Advance(TimeSpan.FromHours(6));
        if (firstPushFails)
        {
            server.Sender.Answer = new(AppPushOutcome.Failed);
            await UploadAsync(server, site, 110);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        await EndsAsync(server, site, phone, ended);
        await StartsDuringAsync(server, site, TimeSpan.FromHours(3));

        server.Sender.Sent.Any(push => push.LiveActivity!.Event == LiveActivityEvents.Start).Should().Be(!dismissed);
    }

    /// <summary>The person swipes just before the renewal, and the first push after it gets no answer.</summary>
    [Theory]
    [InlineData(AppPushOutcome.Failed)]
    [InlineData(AppPushOutcome.Refused)]
    public async Task Without_an_answer_about_the_running_activity_none_is_started(AppPushOutcome outcome)
    {
        var (server, site, phone) = await PhoneAsync();
        await StartsDuringAsync(server, site, TimeSpan.FromMinutes(415));
        server.Sender.Answer = new(outcome);
        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(5))).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await EndsAsync(server, site, phone);

        (await StartsDuringAsync(server, site, TimeSpan.FromHours(3))).Should().BeEmpty();
    }

    /// <summary>The app registers in the background, and slower than the person swipes.</summary>
    [Fact]
    public async Task A_swipe_before_the_registration_of_the_activity_arrived_counts()
    {
        var (server, site, phone) = await PhoneAsync();
        var swiped = _clock.GetUtcNow().AddMinutes(420);
        await StartsDuringAsync(server, site, TimeSpan.FromMinutes(420));
        _clock.Advance(TimeSpan.FromMinutes(2));
        var next = await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityUpdate);

        await EndsAsync(server, site, phone with { Update = next }, swiped.AddSeconds(3));

        (await StartsDuringAsync(server, site, TimeSpan.FromHours(9))).Should().BeEmpty();
        await using var db = Context(site);
        (await db.AppPushTokens.SingleAsync()).DismissedAt.Should().Be(swiped.AddSeconds(3).UtcDateTime);
    }

    /// <summary>The activity ran out while no reading came, and the app registers its tokens one after the other.</summary>
    [Fact]
    public async Task An_app_that_is_opened_with_no_activity_gets_the_time_to_start_one()
    {
        var (server, site, phone) = await PhoneAsync();
        _clock.Advance(TimeSpan.FromHours(20));
        var before = (await SendableAsync(server, site)).Single(t => t.Kind == AppPushTokenKinds.LiveActivityStart);
        await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityStart, phone.Start);

        (await server.InSiteAsync(site, services => services.GetRequiredService<IAppPushTokenRepository>()
            .ClaimPushAsync(before, Now, Now, default))).Should().BeFalse();
        await EndsAsync(server, site, phone);
        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(40))).Should().Equal(30);
    }

    /// <summary>One that runs is renewed in time, however often the person opens the app.</summary>
    [Fact]
    public async Task Opening_the_app_does_not_delay_a_renewal()
    {
        var (server, site, phone) = await PhoneAsync();
        await StartsDuringAsync(server, site, TimeSpan.FromMinutes(415));
        await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityStart, phone.Start);

        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(5))).Should().Equal(5);
    }

    /// <summary>Another server started the next activity after this one read the tokens, and the app ended the old one.</summary>
    [Fact]
    public async Task A_dismissal_that_was_decided_before_another_start_is_not_stored()
    {
        var (server, site, phone) = await PhoneAsync();
        var before = (await SendableAsync(NewServer(), site)).ToDictionary(t => t.Kind);
        await StartsDuringAsync(server, site, TimeSpan.FromMinutes(420));

        await server.InSiteAsync(site, services => services.GetRequiredService<IAppPushTokenRepository>().RemoveDeadAsync(
            before[AppPushTokenKinds.LiveActivityUpdate], Now, before[AppPushTokenKinds.LiveActivityStart], default));

        await using var db = Context(site);
        (await db.AppPushTokens.SingleAsync()).DismissedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_dismissal_on_one_phone_says_nothing_of_the_other_phone_of_the_person()
    {
        var (server, site, phone) = await PhoneAsync();
        var second = await RegisterAsync(
            server, site, phone.Person, AppPushTokenKinds.LiveActivityStart, install: "phone-2");
        await EndsAsync(server, site, phone);

        await StartsDuringAsync(server, site, TimeSpan.FromMinutes(30));
        server.Sender.Sent.Skip(1).Select(push => push.Token).Should().Equal(second);

        await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityStart, second, "phone-2");
        await using var db = Context(site);
        (await db.AppPushTokens.SingleAsync(t => t.InstallId == Install)).DismissedAt.Should().NotBeNull();
    }

    /// <summary>The app got the new activity and ended the old one, but its registration did not arrive.</summary>
    [Fact]
    public async Task The_end_of_an_activity_that_a_new_one_replaces_is_no_dismissal()
    {
        var (server, site, phone) = await PhoneAsync();
        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(420))).Should().Equal(420);
        _clock.Advance(TimeSpan.FromMinutes(5));

        await EndsAsync(server, site, phone);

        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(30))).Should().Equal(25);
    }

    /// <summary>Apple says since when the token is dead, and the app was opened after that.</summary>
    [Fact]
    public async Task An_app_that_was_opened_after_the_swipe_gets_half_an_hour_and_no_dismissal()
    {
        var (server, site, phone) = await PhoneAsync();
        _clock.Advance(TimeSpan.FromHours(2));
        var swiped = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityStart, phone.Start);
        _clock.Advance(TimeSpan.FromMinutes(1));

        await EndsAsync(server, site, phone, swiped);

        server.Sender.Sent.Should().ContainSingle();
        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(40))).Should().Equal(30);
    }

    [Fact]
    public async Task The_wait_grows_with_each_start_that_no_app_answers_also_over_restarts_and_a_registration_sets_it_back()
    {
        var server = NewServer();
        var site = await SeedSiteAsync();
        var person = await SeedPersonAsync(site);
        var start = await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityStart);

        List<int> minutes = [];
        for (var hour = 0; hour < 13; hour++)
        {
            server = NewServer();
            minutes.AddRange((await StartsDuringAsync(server, site, TimeSpan.FromHours(1))).Select(minute => hour * 60 + minute));
        }

        minutes.Should().Equal(30, 60, 120, 240, 480, 720);

        await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityStart, start);
        (await StartsDuringAsync(server, site, TimeSpan.FromMinutes(65))).Should().Equal(30, 60);
    }

    [Theory]
    [InlineData(AppPushOutcome.Sent, 1)]
    [InlineData(AppPushOutcome.Refused, 0)]
    [InlineData(AppPushOutcome.Failed, 0)]
    [InlineData(AppPushOutcome.TooMany, 0)]
    public async Task Only_a_start_that_Apple_took_counts(AppPushOutcome outcome, int counted)
    {
        var server = NewServer();
        var site = await SeedSiteAsync();
        await RegisterAsync(server, site, await SeedPersonAsync(site), AppPushTokenKinds.LiveActivityStart);
        server.Sender.Answer = new(outcome);

        _clock.Advance(TimeSpan.FromMinutes(30));
        await UploadAsync(server, site, 110);

        server.Sender.Sent.Should().ContainSingle();
        await using var db = Context(site);
        (await db.AppPushTokens.SingleAsync()).UnansweredStarts.Should().Be(counted);
    }

    /// <summary>The phone can be faster than the answer of Apple.</summary>
    [Theory]
    [InlineData(AppPushOutcome.Sent)]
    [InlineData(AppPushOutcome.Failed)]
    public async Task A_registration_while_the_start_is_under_way_answers_it(AppPushOutcome outcome)
    {
        var server = NewServer();
        var site = await SeedSiteAsync();
        var person = await SeedPersonAsync(site);
        await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityStart);
        server.Sender.Answer = new(outcome);
        server.Sender.OnSend = (_, _) => RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityUpdate);

        _clock.Advance(TimeSpan.FromMinutes(30));
        await UploadAsync(server, site, 110);

        await using var db = Context(site);
        (await db.AppPushTokens.SingleAsync(t => t.Kind == AppPushTokenKinds.LiveActivityStart)).UnansweredStarts.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_that_another_server_decided_before_is_not_claimed(bool dismissed)
    {
        var (server, site, phone) = await PhoneAsync();
        if (!dismissed)
        {
            _clock.Advance(TimeSpan.FromHours(9));
            await UploadAsync(server, site, 110);
        }

        var before = (await SendableAsync(NewServer(), site)).Single(t => t.Kind == AppPushTokenKinds.LiveActivityStart);
        _clock.Advance(TimeSpan.FromMinutes(1));
        if (dismissed)
            await EndsAsync(server, site, phone);
        else
            await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityUpdate);

        (await server.InSiteAsync(site, services => services.GetRequiredService<IAppPushTokenRepository>()
            .ClaimPushAsync(before, Now, Now, default))).Should().BeFalse();
    }

    /// <summary>What one phone or person does says nothing of another one.</summary>
    [Fact]
    public async Task A_dismissal_is_that_of_one_person()
    {
        var (server, site, phone) = await PhoneAsync();
        var other = await SeedPersonAsync(site);
        var start = await RegisterAsync(server, site, other, AppPushTokenKinds.LiveActivityStart);
        await EndsAsync(server, site, phone);

        await StartsDuringAsync(server, site, TimeSpan.FromMinutes(30));

        server.Sender.Sent.Skip(1).Select(push => push.Token).Should().Equal(start);
    }

    [Fact]
    public async Task The_token_of_the_next_activity_takes_the_place_of_the_last_and_gets_the_reading_at_once()
    {
        var (server, site, phone) = await PhoneAsync();
        await UploadAsync(server, site, 110);
        var next = await RegisterAsync(server, site, phone.Person, AppPushTokenKinds.LiveActivityUpdate);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await server.RunAsync();

        server.Sender.Sent.Select(push => push.Token).Should().Equal(phone.Update, next);
        await using var db = Context(site);
        (await db.AppPushTokens.CountAsync()).Should().Be(2);
    }

    /// <summary>Apple changes the start token now and then, and that must not open a new half hour.</summary>
    [Fact]
    public async Task A_new_start_token_keeps_the_time_of_the_last_try()
    {
        var server = NewServer();
        var site = await SeedSiteAsync();
        var person = await SeedPersonAsync(site);
        await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityStart);
        _clock.Advance(TimeSpan.FromMinutes(30));
        await UploadAsync(server, site, 110);
        server.Sender.Sent.Should().ContainSingle();

        await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityStart);
        _clock.Advance(TimeSpan.FromMinutes(25));
        await UploadAsync(server, site, 110);
        server.Sender.Sent.Should().ContainSingle();
    }

    private sealed record Phone(AppPushOwner Person, string Update, string Start);

    /// <summary>A phone of a person who may read glucose, with an activity that the app just started.</summary>
    private async Task<(AppPushServer Server, Guid Site, Phone Phone)> PhoneAsync()
    {
        var server = NewServer();
        var site = await SeedSiteAsync();
        var person = await SeedPersonAsync(site);
        return (server, site, new(person,
            await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityUpdate),
            await RegisterAsync(server, site, person, AppPushTokenKinds.LiveActivityStart)));
    }

    private async Task EndAsync(AppPushServer server, Guid site, AppPushOwner person, string end)
    {
        if (end == "turned off")
        {
            await TurnOffAsync(server, site, person);
            return;
        }

        await using var db = Context(site);
        var member = await db.TenantMembers.SingleAsync(m => m.SubjectId == person.SubjectId);
        switch (end)
        {
            case "membership removed": db.TenantMembers.Remove(member); break;
            case "permission gone": member.DirectPermissions = [Scope.TreatmentsRead]; break;
            case "limited to 24 hours": member.LimitTo24Hours = true; break;
            case "grant revoked": (await db.OAuthGrants.SingleAsync(g => g.Id == person.GrantId)).RevokedAt = Now; break;
            default: throw new ArgumentOutOfRangeException(nameof(end), end, null);
        }

        await db.SaveChangesAsync();
    }

    private static Task<bool> TurnOffAsync(AppPushServer server, Guid site, AppPushOwner person) =>
        server.InSiteAsync(site, async services =>
        {
            await services.GetRequiredService<IAppPushTokenRepository>().RemoveLiveActivityAsync(person, Install);
            return true;
        });

    private Task<string> RegisterAsync(AppPushServer server, Guid site, AppPushOwner person, string kind, string? token = null,
        string install = Install) =>
        server.InSiteAsync(site, async services =>
        {
            token ??= $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
            var registered = await services.GetRequiredService<AppPushTokens>().RegisterAsync(
                person, new AppPushSignIn(null, _clock.GetUtcNow()),
                new AppPushTokenWrite { Kind = kind, InstallId = install, Token = token, Environment = "sandbox", AppId = AppId },
                replaces: null, default);
            registered!.Value.Outcome.Should().Be(AppPushTokenOutcome.Registered);
            return token;
        });

    private NocturneDbContext Context(Guid site) => TestContexts.Context(database.AppConnectionString, site);

    private async Task<Guid> SeedSiteAsync()
    {
        var site = Guid.CreateVersion7();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, site);
        return site;
    }

    private async Task<AppPushOwner> SeedPersonAsync(Guid site, string? preferences = null, List<string>? scopes = null)
    {
        var person = new AppPushOwner(Guid.CreateVersion7(), Guid.CreateVersion7());
        var client = Guid.CreateVersion7();
        await using var db = Context(site);
        db.Subjects.Add(new SubjectEntity { Id = person.SubjectId, Name = "follower", Preferences = preferences });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = site,
            SubjectId = person.SubjectId,
            DirectPermissions = scopes ?? [Scope.GlucoseRead],
        });
        db.OAuthClients.Add(new OAuthClientEntity { Id = client, ClientId = $"app-{client:N}", RedirectUris = "[]" });
        db.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = person.GrantId,
            ClientEntityId = client,
            SubjectId = person.SubjectId,
            GrantType = OAuthGrantTypes.App,
            Scopes = scopes ?? [Scope.GlucoseRead],
        });
        db.OAuthRefreshTokens.Add(new OAuthRefreshTokenEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = site,
            GrantId = person.GrantId,
            TokenHash = $"{Guid.NewGuid():N}",
            IssuedAt = Now,
            ExpiresAt = Now.AddDays(30),
        });
        await db.SaveChangesAsync();
        return person;
    }

    private async Task StoreAsync(Guid site, DateTime at, double mgdl)
    {
        await using var db = Context(site);
        db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = site, Timestamp = at, Mgdl = mgdl });
        await db.SaveChangesAsync();
    }

    private async Task UploadAsync(AppPushServer server, Guid site, double mgdl)
    {
        await StoreAsync(site, Now, mgdl);
        await server.AskAsync(site);
        await server.RunAsync();
    }

    private static Task<IReadOnlyList<AppPushTarget>> SendableAsync(AppPushServer server, Guid site) =>
        server.InSiteAsync(site, services =>
            services.GetRequiredService<AppPushTokens>().GetSendableAsync(AppPushTokenKinds.LiveActivity, default));

    private AppPushServer NewServer(IAppPushSender? sender = null)
    {
        var server = new AppPushServer(
            database.AppConnectionString, _clock, new AppPushOptions().MinimumGap, canSend: true, sender, AppId, LiveActivityPushJob.JobName,
            services =>
            {
                services.AddSingleton(_reads);
                services.AddScoped<IWidgetSummaryService, NewestReading>();
                services.AddScoped<SubjectGlucoseUnits>();
                services.AddSingleton(_siteUnits.Object);
            });
        _servers.Add(server);
        return server;
    }

    /// <summary>What a test gives and sees of the reads of <see cref="NewestReading"/>.</summary>
    private sealed class SummaryReads
    {
        public GlucoseStatus Status { get; set; } = GlucoseStatus.InRange;
        public double? Delta { get; set; }
        public SensorRangeSide? Outside { get; set; }
        public Func<Task>? OnRead { get; set; }
        public List<(bool Clamped, bool ReadsTherapy)> Seen { get; } = [];
    }

    /// <summary>The newest stored reading. How the server classifies it is for the tests of the real service.</summary>
    private sealed class NewestReading(
        SummaryReads reads, ICanonicalGlucoseService glucose, ICategoryReadContext reader, TimeProvider clock) : IWidgetSummaryService
    {
        public async Task<V4GlucoseReading?> GetClassifiedReadingAsync(bool readsTherapyProfile, CancellationToken cancellationToken = default)
        {
            var newest = await glucose.GetLatestAsync(DeviceClockSkew.LatestCredible(clock.GetUtcNow().UtcDateTime), cancellationToken);
            reads.Seen.Add((reader.IsHistoryClamped, readsTherapyProfile));
            await (reads.OnRead?.Invoke() ?? Task.CompletedTask);
            return newest is null ? null : new V4GlucoseReading
            {
                Sgv = newest.Mgdl,
                Direction = Direction.Flat,
                Delta = reads.Delta,
                Mills = newest.Mills,
                Status = reads.Status,
                OutsideSensorRange = reads.Outside,
            };
        }

        public Task<V4SummaryResponse> GetSummaryAsync(
            int hours = 0, bool includePredictions = false, SummaryAlarmViewer? alarmViewer = null, bool readsTherapyProfile = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<V4GlucoseReading?> GetCurrentReadingAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
