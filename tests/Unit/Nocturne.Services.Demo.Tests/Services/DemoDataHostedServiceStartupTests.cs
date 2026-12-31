using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models.Demo;
using Nocturne.Services.Demo.Configuration;
using Nocturne.Services.Demo.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Services.Demo.Tests.Services;

public class DemoDataHostedServiceStartupTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The days the service is configured to seed, which <see cref="FakeDemoApi"/>'s seed writes.</summary>
    private const int SeedDays = 90;

    private static DemoModeConfiguration Config(
        int resetIntervalMinutes = 0,
        bool clearOnStartup = false,
        bool regenerateOnStartup = false,
        int visitorResetIntervalMinutes = 0) => new()
        {
            IntervalMinutes = 5,
            BackfillDays = SeedDays,
            ResetIntervalMinutes = resetIntervalMinutes,
            VisitorResetIntervalMinutes = visitorResetIntervalMinutes,
            ClearOnStartup = clearOnStartup,
            RegenerateOnStartup = regenerateOnStartup,
        };

    private static GlucoseHistory History(DateTime oldest, DateTime newest) =>
        new(new GlucoseReading(110, oldest), new GlucoseReading(120, newest));

    private static GlucoseHistory SeededHistory(DateTime lastReset, DateTime newest) =>
        History(lastReset.AddDays(-SeedDays), newest);

    [Fact]
    public void The_defaults_do_not_force_regeneration()
    {
        var config = new DemoModeConfiguration();

        config.ClearOnStartup.Should().BeFalse();
        config.RegenerateOnStartup.Should().BeFalse();
    }

    [Fact]
    public void Regenerates_an_empty_tenant()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, Now.AddHours(-1), GlucoseHistory.Empty)
            .Should().BeTrue();
    }

    [Fact]
    public void Keeps_fresh_data_across_a_restart()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, Now.AddDays(-1), SeededHistory(Now.AddDays(-1), Now.AddMinutes(-7)))
            .Should().BeFalse();
    }

    [Fact]
    public void Keeps_data_whose_newest_reading_is_exactly_at_the_staleness_limit()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, Now.AddDays(-1), SeededHistory(Now.AddDays(-1), Now.AddMinutes(-15)))
            .Should().BeFalse();
    }

    [Fact]
    public void Regenerates_data_left_stale_by_a_long_outage()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, Now.AddDays(-1), SeededHistory(Now.AddDays(-1), Now.AddMinutes(-16)))
            .Should().BeTrue();
    }

    [Fact]
    public void Keeps_the_data_when_the_history_could_not_be_read()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, Now.AddDays(-1), history: null)
            .Should().BeFalse();
    }

    [Fact]
    public void Regenerates_a_history_that_does_not_reach_back_past_the_last_reset()
    {
        var lastReset = Now.AddHours(-2);

        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, lastReset, History(lastReset.AddMinutes(1), Now.AddMinutes(-2)))
            .Should().BeTrue();
    }

    [Fact]
    public void Keeps_a_history_with_no_recorded_reset_to_judge_it_by()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, lastResetUtc: null, History(Now.AddHours(-1), Now.AddMinutes(-2)))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Either_force_setting_regenerates_fresh_data(bool clearOnStartup, bool regenerateOnStartup)
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(
                Config(clearOnStartup: clearOnStartup, regenerateOnStartup: regenerateOnStartup),
                Now,
                Now.AddMinutes(-1),
                SeededHistory(Now.AddMinutes(-1), Now.AddMinutes(-1)))
            .Should().BeTrue();
    }

    [Fact]
    public void A_restart_before_the_reset_is_due_keeps_the_data_and_the_original_reset_time()
    {
        var config = Config(resetIntervalMinutes: 60);
        var lastReset = Now.AddMinutes(-40);

        DemoDataHostedService
            .ShouldRegenerateOnStartup(config, Now, lastReset, SeededHistory(lastReset, Now.AddMinutes(-2)))
            .Should().BeFalse();
        DemoDataHostedService.NextResetDue(config, lastReset)
            .Should().Be(Now.AddMinutes(20));
    }

    [Fact]
    public void A_restart_after_the_reset_fell_due_regenerates_even_when_the_history_could_not_be_read()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(resetIntervalMinutes: 60), Now, Now.AddMinutes(-70), history: null)
            .Should().BeTrue();
    }

    [Fact]
    public void A_tenant_with_no_recorded_reset_is_due_for_one()
    {
        DemoDataHostedService
            .ShouldRegenerateOnStartup(
                Config(resetIntervalMinutes: 60), Now, lastResetUtc: null, History(Now.AddDays(-90), Now.AddMinutes(-2)))
            .Should().BeTrue();
    }

    [Fact]
    public void No_reset_is_scheduled_when_periodic_resets_are_off()
    {
        DemoDataHostedService.NextResetDue(Config(), Now.AddDays(-30)).Should().BeNull();
        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, Now.AddDays(-30), SeededHistory(Now.AddDays(-30), Now.AddMinutes(-2)))
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_start_with_fresh_data_neither_resets_nor_seeds()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1) };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api);

        api.Calls.Should().NotContain([FakeDemoApi.Reset, FakeDemoApi.Seed]);
    }

    [Fact]
    public async Task A_start_with_fresh_data_still_seeds_each_person_of_the_clinic_for_the_days_a_person_holds()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1) };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api);

        api.PersonSeeds.Should().Equal(DemoClinic.People.Select(p => (p.Key, DemoClinic.PersonBackfillDays)));
    }

    [Fact]
    public async Task A_regeneration_seeds_the_host_and_then_each_person_after_the_realtime_stream_has_resumed()
    {
        var api = new FakeDemoApi();

        await RunStartupAsync(Config(), api);

        api.Calls.Should().ContainInOrder(
            [FakeDemoApi.Reset, FakeDemoApi.Seed, FakeDemoApi.Tick, .. DemoClinic.People.Select(p => FakeDemoApi.SeedOf(p.Key))]);
    }

    [Fact]
    public async Task A_start_that_keeps_the_data_seeds_the_people_only_after_the_first_tick()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1) };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api);

        api.Calls.IndexOf(FakeDemoApi.Tick).Should().BeLessThan(api.Calls.IndexOf(FakeDemoApi.SeedOf(DemoClinic.People[0].Key)));
    }

    [Fact]
    public async Task A_person_who_cannot_be_seeded_leaves_the_rest_seeded_and_the_ticks_running()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), PersonSeedFails = DemoClinic.People[1].Key };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api);

        api.PersonSeeds.Select(s => s.Person).Should().Equal(DemoClinic.People.Select(p => p.Key));
        api.Calls.Should().Contain(FakeDemoApi.Tick);
    }

    [Fact]
    public async Task A_start_reads_the_reset_schedule_from_the_tenant()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddMinutes(-40) };
        api.Readings(Now.AddDays(-90), Now.AddMinutes(-2));

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.Calls.Should().NotContain(FakeDemoApi.Reset);
    }

    [Fact]
    public async Task A_transient_read_failure_does_not_wipe_fresh_data()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), FailedReads = 2 };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api);

        api.Calls.Should().NotContain([FakeDemoApi.Reset, FakeDemoApi.Seed]);
    }

    [Fact]
    public async Task A_history_that_cannot_be_read_at_all_keeps_the_data()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), FailedReads = int.MaxValue };

        await RunStartupAsync(Config(), api);

        api.Calls.Should().NotContain([FakeDemoApi.Reset, FakeDemoApi.Seed]);
        api.Calls.Should().Contain(FakeDemoApi.Tick);
    }

    [Fact]
    public async Task A_start_on_an_empty_tenant_regenerates_and_schedules_from_the_stamped_reset()
    {
        var api = new FakeDemoApi();

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.Calls.Should().ContainInOrder(FakeDemoApi.Reset, FakeDemoApi.Seed, FakeDemoApi.StatusUpdate);
        api.StatusPatches.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new StatusPatch(api.LastResetAt!.Value.AddMinutes(60), null, null));
    }

    [Fact]
    public async Task A_start_with_no_recorded_visitor_reset_records_one_an_interval_away()
    {
        var api = new FakeDemoApi();
        api.Readings(Now.AddDays(-90), Now);

        await RunStartupAsync(Config(visitorResetIntervalMinutes: 60), api);

        api.Calls.Should().NotContain(FakeDemoApi.Reset);
        var patch = api.StatusPatches.Should().ContainSingle().Which;
        patch.NextResetAt.Should().BeNull();
        patch.NextVisitorResetAt.Should().BeCloseTo(Now.AddMinutes(60), TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task The_loop_runs_a_due_visitor_reset_and_records_the_next_one_an_interval_later(HttpStatusCode answer)
    {
        var due = Now.AddMinutes(12);
        var api = new FakeDemoApi { NextVisitorResetAt = due, VisitorResetAnswer = answer };
        api.Readings(Now.AddDays(-90), Now);

        await RunStartupAsync(
            Config(visitorResetIntervalMinutes: 60), api,
            until: () => api.StatusPatches.Count > 0, step: TimeSpan.FromSeconds(30));

        api.Calls.Should().ContainInOrder(FakeDemoApi.VisitorReset, FakeDemoApi.StatusUpdate);
        api.VisitorResetCalledAt.Should().BeOnOrAfter(due).And.BeCloseTo(due, TimeSpan.FromMinutes(1));
        var patch = api.StatusPatches.Should().ContainSingle().Which;
        patch.NextResetAt.Should().BeNull();
        patch.NextVisitorResetAt.Should().BeOnOrAfter(api.VisitorResetFinishedAt!.Value.AddMinutes(60))
            .And.BeCloseTo(api.VisitorResetFinishedAt.Value.AddMinutes(60), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_start_keeps_the_recorded_visitor_reset()
    {
        var api = new FakeDemoApi { NextVisitorResetAt = Now.AddMinutes(30) };
        api.Readings(Now.AddDays(-90), Now);

        await RunStartupAsync(Config(visitorResetIntervalMinutes: 60), api);

        api.Calls.Should().NotContain(FakeDemoApi.StatusUpdate);
    }

    [Fact]
    public async Task A_failed_seed_is_not_recorded_as_a_reset()
    {
        var api = new FakeDemoApi { SeedFails = true };

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.Calls.Should().ContainInOrder(FakeDemoApi.Reset, FakeDemoApi.Seed);
        api.Calls.Should().NotContain(FakeDemoApi.StatusUpdate);
    }

    [Fact]
    public async Task A_restart_after_a_failed_seed_regenerates_rather_than_keeping_the_realtime_readings()
    {
        var api = new FakeDemoApi { SeedFails = true };
        await RunStartupAsync(Config(), api);
        api.Calls.Clear();
        api.SeedFails = false;

        await RunStartupAsync(Config(), api);

        api.Calls.Should().ContainInOrder(FakeDemoApi.Reset, FakeDemoApi.Seed);
    }

    [Fact]
    public void Regenerates_a_history_holding_only_the_newest_day_of_its_seed()
    {
        var lastReset = Now.AddHours(-2);

        DemoDataHostedService
            .ShouldRegenerateOnStartup(Config(), Now, lastReset, History(lastReset.AddDays(-1), Now.AddMinutes(-2)))
            .Should().BeTrue("a seed writes its newest day first, so one cut short holds little more");
    }

    [Fact]
    public void Keeps_a_history_reaching_back_all_but_a_day_of_its_seed()
    {
        var lastReset = Now.AddHours(-2);

        DemoDataHostedService
            .ShouldRegenerateOnStartup(
                Config(), Now, lastReset, History(lastReset.AddDays(-(SeedDays - 1)), Now.AddMinutes(-2)))
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_start_during_a_seed_still_running_follows_it_rather_than_regenerating()
    {
        var lastReset = Now.AddHours(-1);
        var api = new FakeDemoApi
        {
            LastResetAt = lastReset,
            PendingPolls = 3,
            SeedFinishes = a => a.Readings(lastReset.AddDays(-SeedDays), Now.AddMinutes(1)),
        };
        api.Readings(lastReset.AddDays(-1), Now.AddMinutes(-1));

        await RunStartupAsync(Config(), api);

        api.Calls.Should().NotContain([FakeDemoApi.Reset, FakeDemoApi.Seed]);
        api.Calls.Where(c => c == FakeDemoApi.SeedStatus).Should().HaveCount(4, "it reads the status until the seed is done");
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(60, 0)]
    public async Task A_start_after_an_unfinished_reset_resets_again_whatever_is_left(int nextResetInMinutes, int resets)
    {
        var api = new FakeDemoApi
        {
            LastResetAt = Now.AddDays(-1),
            NextResetAt = Now.AddMinutes(nextResetInMinutes),
            PendingPolls = 1,
        };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api);

        api.Calls.Count(c => c == FakeDemoApi.Reset).Should().Be(resets);
    }

    [Fact]
    public async Task A_regeneration_ticks_once_the_newest_day_is_in_and_logs_once_the_whole_seed_is_done()
    {
        const int polls = 4;
        var api = new FakeDemoApi { PollsPerSeed = polls };
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, logger: logger, then: (_, until) =>
            until("the regeneration logged", () => RegenerationLogs(logger) > 0));

        api.Calls.Should().ContainInOrder(FakeDemoApi.Reset, FakeDemoApi.Seed, FakeDemoApi.Tick, FakeDemoApi.SeedFinished);
        api.OldestAtFirstTick.Should().BeOnOrAfter(Now.AddDays(-1), "the older history is still being written");
        RegenerationDurations(logger).Should().ContainSingle().Which.Should().BeGreaterThanOrEqualTo(
            polls * DemoApiClient.SeedPollInterval, "the time covers the whole seed");
    }

    [Fact]
    public async Task A_regeneration_does_not_tick_before_the_newest_day_is_stored()
    {
        var api = new FakeDemoApi { PollsPerSeed = 4, NewestDayPolls = 2 };

        await RunStartupAsync(Config(), api);

        api.OldestAtFirstTick.Should().NotBeNull("the first tick continues from the stored newest day");
    }

    [Fact]
    public async Task A_regeneration_requested_while_paused_stays_paused()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), PollsPerSeed = 2 };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, logger: logger, then: async (service, until) =>
        {
            service.Pause();
            var pausedAt = api.Clock.GetUtcNow();
            int TicksSince(int from)
            {
                lock (api.Calls)
                    return api.Calls.Skip(from).Count(c => c == FakeDemoApi.Tick);
            }

            int callsAtPause;
            lock (api.Calls)
                callsAtPause = api.Calls.Count;
            await until("the paused loop past its next tick", () => api.Clock.GetUtcNow() >= pausedAt.AddMinutes(6));
            TicksSince(callsAtPause).Should().Be(0, "a paused loop posts no readings");

            service.RequestRegeneration();
            await until("the regeneration logged", () => RegenerationLogs(logger) > 0);
            service.State.Should().Be(DemoServiceState.Paused, "only a reconfigure resumes the stream");
        });
    }

    [Fact]
    public async Task A_start_that_keeps_the_data_continues_from_the_newest_reading()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), NewestMgdl = 250 };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api);

        api.FirstTickMgdl.Should().BeGreaterThan(
            125, "one step from the stored 250 mg/dL stays above it, while a fresh generator starts at 120 and falls");
    }

    [Fact]
    public async Task A_regeneration_stops_following_the_one_it_replaces()
    {
        var api = new FakeDemoApi { PollsPerSeed = 1_000 };
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, until: () => api.FirstTick.Task.IsCompleted, logger: logger, then: async (service, until) =>
        {
            await until("a minute into the first seed", () => api.Clock.GetUtcNow() >= Now.AddMinutes(1));
            var requestedAt = api.Clock.GetUtcNow();
            api.PollsPerSeed = 2;
            service.RequestRegeneration();
            await until("the regeneration logged", () => RegenerationLogs(logger) > 0);

            RegenerationDurations(logger).Should().ContainSingle().Which.Should().BeLessThanOrEqualTo(
                api.Clock.GetUtcNow() - requestedAt, "the replaced regeneration is not followed to a log of its own");
        });
    }

    [Fact]
    public async Task A_seed_whose_row_is_missing_for_a_while_is_not_taken_as_finished()
    {
        var api = new FakeDemoApi { PollsPerSeed = 2, MissingRowPolls = 3 };

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.Calls.Should().ContainInOrder(
            FakeDemoApi.SeedFinished, FakeDemoApi.StatusUpdate, FakeDemoApi.SeedOf(DemoClinic.People[0].Key));
    }

    [Fact]
    public async Task A_reconfigure_resumes_the_realtime_stream_once_the_newest_day_is_in()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), PollsPerSeed = 1_000 };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api, then: (service, until) =>
        {
            service.Reconfigure();
            return until("a tick after the reconfigured seed", () =>
            {
                lock (api.Calls)
                    return api.Calls.Skip(api.Calls.LastIndexOf(FakeDemoApi.Seed) + 1).Contains(FakeDemoApi.Tick)
                        && api.Calls.Contains(FakeDemoApi.Seed);
            });
        });

        api.Calls.Should().NotContain(FakeDemoApi.SeedFinished, "the seed is still writing its older history");
    }

    [Fact]
    public async Task A_seed_the_job_gave_up_is_not_recorded_as_a_reset()
    {
        var api = new FakeDemoApi { PollsPerSeed = 2, SeedGivesUp = true };

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.Calls.Should().ContainInOrder(FakeDemoApi.Reset, FakeDemoApi.Seed);
        api.Calls.Should().NotContain(FakeDemoApi.StatusUpdate);
    }

    [Fact]
    public async Task The_next_reset_is_measured_from_the_reset_the_api_stamped()
    {
        var api = new FakeDemoApi { ResetTakes = TimeSpan.FromMinutes(10) };

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.StatusPatches.Select(p => p.NextResetAt).OfType<DateTime>().Should().ContainSingle()
            .Which.Should().Be(api.LastResetAt!.Value.AddMinutes(60));
    }

    [Fact]
    public void A_given_up_seed_has_not_finished_whatever_finished_before_it() =>
        new DemoSeedStatus(Pending: false, GaveUp: true, Attempts: DemoClinic.SeedAttempts, LastError: "boom", LastCompletedAt: Now.AddDays(-1))
            .Finished.Should().BeFalse();

    [Fact]
    public async Task A_reset_whose_time_cannot_be_read_back_is_measured_from_when_the_regeneration_started()
    {
        var api = new FakeDemoApi { StatusFailuresAfterReset = 1 };

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api, then: (_, until) => until("two more ticks", () =>
        {
            lock (api.Calls)
                return api.Calls.Count(c => c == FakeDemoApi.Tick) >= 3;
        }));

        api.Calls.Count(c => c == FakeDemoApi.Reset).Should().Be(1, "the next reset is an interval after this one");
        api.StatusPatches.Select(p => p.NextResetAt).OfType<DateTime>().Should().ContainSingle()
            .Which.Should().BeCloseTo(Now.AddMinutes(60), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_seed_whose_status_reads_fail_for_a_while_is_still_followed_to_its_end()
    {
        var api = new FakeDemoApi { PollsPerSeed = 2, StatusReadFailures = DemoApiClient.SeedPollFailures - 1 };

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.FailedStatusReads.Should().Be(DemoApiClient.SeedPollFailures - 1);
        api.Calls.Should().ContainInOrder(FakeDemoApi.Reset, FakeDemoApi.Seed, FakeDemoApi.StatusUpdate);
    }

    [Fact]
    public async Task A_seed_whose_status_cannot_be_read_is_given_up_after_its_failed_reads()
    {
        var api = new FakeDemoApi { PollsPerSeed = 2, StatusReadFailures = int.MaxValue };

        await RunStartupAsync(Config(resetIntervalMinutes: 60), api);

        api.FailedStatusReads.Should().Be(DemoApiClient.SeedPollFailures);
        api.Calls.Should().NotContain(FakeDemoApi.StatusUpdate);
    }

    [Fact]
    public async Task A_start_that_cannot_read_a_running_seed_warns_and_goes_on()
    {
        var api = new FakeDemoApi { PendingPolls = 1, StatusReadFailures = 1 };
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, logger: logger);

        logger.Messages.Should().Contain("Failed to follow the demo seed still running");
        api.Calls.Should().Contain(FakeDemoApi.Tick);
    }

    [Fact]
    public async Task The_regeneration_is_logged_once_every_person_is_seeded()
    {
        var api = new FakeDemoApi { PersonSeedTakes = TimeSpan.FromMinutes(1) };
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, logger: logger, then: (_, until) =>
            until("the regeneration logged", () => RegenerationLogs(logger) > 0));

        RegenerationDurations(logger).Should().ContainSingle().Which.Should().BeGreaterThanOrEqualTo(
            TimeSpan.FromMinutes(DemoClinic.People.Count), "the time covers every person's seed");
    }

    [Fact]
    public async Task A_seed_being_waited_for_is_read_once_a_poll_interval()
    {
        var api = new FakeDemoApi { PollsPerSeed = 3 };

        await RunStartupAsync(Config(), api);

        var reads = api.StatusReads.Skip(1).Select(r => r.At).ToList();
        reads.Should().HaveCountGreaterThanOrEqualTo(3);
        reads.Zip(reads.Skip(1)).Should().OnlyContain(
            pair => pair.Second - pair.First >= DemoApiClient.SeedPollInterval, "the client waits between reads");
    }

    [Fact]
    public async Task A_persons_seed_is_followed_by_that_persons_status()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), PollsPerPersonSeed = 1 };
        api.Readings(Now.AddDays(-SeedDays - 1), Now.AddMinutes(-2));

        await RunStartupAsync(Config(), api, until: () =>
        {
            lock (api.StatusReads)
                return api.StatusReads.Select(r => r.Query).Distinct().Count() > DemoClinic.People.Count;
        });

        api.StatusReads.Skip(1).Select(r => r.Query).Distinct().Should().Equal(
            DemoClinic.People.Select(p => $"?person={p.Key}"), "the start reads the host's, then each person's");
    }

    [Fact]
    public async Task A_regeneration_on_request_is_run_by_the_loop_which_seeds_the_people_and_logs_once_they_are_seeded()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1) };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, logger: logger, then: (service, until) =>
        {
            service.RequestRegeneration();
            return until("the regeneration logged", () => RegenerationLogs(logger) > 0);
        });

        api.Calls.Should().ContainInOrder(FakeDemoApi.Reset, FakeDemoApi.Seed, FakeDemoApi.SeedOf(DemoClinic.People[0].Key));
        RegenerationLogs(logger).Should().Be(1);
    }

    [Fact]
    public async Task A_regeneration_on_request_whose_reset_fails_seeds_no_host()
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddDays(-1), ResetFails = true };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, logger: logger, then: (service, until) =>
        {
            service.RequestRegeneration();
            return until("the reset tried", () =>
            {
                lock (api.Calls)
                    return api.Calls.Contains(FakeDemoApi.Reset);
            });
        });

        api.Calls.Should().NotContain(FakeDemoApi.Seed);
        RegenerationLogs(logger).Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1440)]
    public async Task A_failed_reset_is_tried_again_a_generation_interval_later_whether_or_not_resets_are_periodic(int resetIntervalMinutes)
    {
        var api = new FakeDemoApi { LastResetAt = Now.AddMinutes(-5), ResetFails = true };
        api.Readings(Now.AddDays(-91), Now.AddMinutes(-2));
        List<DateTime> Resets()
        {
            lock (api.Calls)
                return [.. api.ResetsAt];
        }

        await RunStartupAsync(Config(resetIntervalMinutes: resetIntervalMinutes), api, then: (service, until) =>
        {
            service.RequestRegeneration();
            return until("the reset tried again", () => Resets().Count == 2);
        });

        var interval = TimeSpan.FromMinutes(Config().IntervalMinutes);
        (Resets()[1] - Resets()[0]).Should().BeCloseTo(interval, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_start_whose_reset_fails_seeds_the_people_without_logging_a_regeneration()
    {
        var api = new FakeDemoApi { ResetFails = true };
        var logger = new ListLogger<DemoDataHostedService>();

        await RunStartupAsync(Config(), api, logger: logger);

        api.PersonSeeds.Should().HaveCount(DemoClinic.People.Count);
        RegenerationLogs(logger).Should().Be(0);
    }

    /// <summary>
    /// Starts the service and waits for <paramref name="until"/>, or for its first tick and every person's seed, then
    /// runs <paramref name="then"/>, which waits through the second argument with the clock running.
    /// </summary>
    private static async Task RunStartupAsync(
        DemoModeConfiguration config, FakeDemoApi api, Func<bool>? until = null, TimeSpan? step = null,
        ListLogger<DemoDataHostedService>? logger = null,
        Func<DemoDataHostedService, Func<string, Func<bool>, Task>, Task>? then = null)
    {
        var (service, clock) = CreateService(config, api, logger);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(
                until is null ? "the service to reach its first realtime tick" : "the service to reach the awaited state",
                until ?? (() => api.FirstTick.Task.IsCompleted),
                step: TimeSpan.FromMilliseconds(5),
                eachStep: () => clock.Advance(step ?? TimeSpan.FromSeconds(1)));
            if (until is null)
            {
                await Eventually.UntilAsync(
                    "the service to ask for every person of the clinic",
                    () => api.PersonSeeds.Count >= DemoClinic.People.Count,
                    step: TimeSpan.FromMilliseconds(5),
                    eachStep: () => clock.Advance(TimeSpan.FromSeconds(1)));
            }

            if (then is not null)
            {
                await then(service, (description, condition) => Eventually.UntilAsync(
                    description,
                    condition,
                    step: TimeSpan.FromMilliseconds(5),
                    eachStep: () => clock.Advance(TimeSpan.FromSeconds(1))));
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private static (DemoDataHostedService Service, FakeTimeProvider Clock) CreateService(
        DemoModeConfiguration config, FakeDemoApi api, ListLogger<DemoDataHostedService>? logger = null)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        api.Clock = clock;
        api.FirstTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = Options.Create(config);
        var service = new DemoDataHostedService(
            new DemoApiClient(new FakeHttpClientFactory(api), clock, NullLogger<DemoApiClient>.Instance),
            options,
            new DemoDataGenerator(
                options,
                new DemoClock(clock, TimeZoneInfo.Utc),
                NullLogger<DemoDataGenerator>.Instance,
                NullLoggerFactory.Instance),
            new DemoServiceHealthCheck(NullLogger<DemoServiceHealthCheck>.Instance),
            clock,
            (ILogger<DemoDataHostedService>?)logger ?? NullLogger<DemoDataHostedService>.Instance);
        return (service, clock);
    }

    private static int RegenerationLogs(ListLogger<DemoDataHostedService> logger) =>
        logger.Messages.Count(m => m.StartsWith("Completed demo data regeneration", StringComparison.Ordinal));

    private static List<TimeSpan> RegenerationDurations(ListLogger<DemoDataHostedService> logger) =>
        logger.Entries.Zip(logger.Properties)
            .Where(e => e.First.Message.StartsWith("Completed demo data regeneration", StringComparison.Ordinal))
            .Select(e => (TimeSpan)e.Second["Duration"]!)
            .ToList();

    private sealed record StatusPatch(DateTime? NextResetAt, DateTime? LastResetAt, DateTime? NextVisitorResetAt);

    private sealed record SeedRequest(int Days, string? Person);

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("http://demo.test/") };
    }

    /// <summary>
    /// The demo admin and tenant endpoints, with the API's reset semantics: a reset empties the
    /// tenant and stamps its last reset time, and a seed writes its newest day at once and the rest of
    /// 90 days up to then when it finishes.
    /// </summary>
    private sealed class FakeDemoApi : HttpMessageHandler
    {
        public const string Reset = "POST /api/v4/admin/demo/reset";
        public const string Seed = "POST /api/v4/admin/demo/seed-extras";

        public static string SeedOf(string person) => $"{Seed} {person}";

        public const string StatusUpdate = "PATCH /api/v4/admin/demo/status";
        public const string SeedStatus = "GET /api/v4/admin/demo/seed-status";
        public const string Tick = "POST /api/v4/glucose/sensor/bulk";
        public const string VisitorReset = "POST /api/v4/admin/demo/visitor-reset";

        /// <summary>Not a call: marks where in <see cref="Calls"/> a seed finished.</summary>
        public const string SeedFinished = "seed finished";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private DateTime? _oldest;
        private DateTime? _newest;

        public FakeTimeProvider Clock { get; set; } = null!;
        public TaskCompletionSource FirstTick { get; set; } = new();
        public DateTime? LastResetAt { get; set; }
        public DateTime? NextResetAt { get; set; }
        public DateTime? NextVisitorResetAt { get; set; }
        public HttpStatusCode VisitorResetAnswer { get; set; } = HttpStatusCode.NoContent;
        public DateTime? VisitorResetCalledAt { get; private set; }
        public DateTime? VisitorResetFinishedAt { get; private set; }
        public int FailedReads { get; set; }
        public bool SeedFails { get; set; }

        /// <summary>The status reads the seed running now stays running for; set it to start with a seed running.</summary>
        public int PendingPolls { get; set; }

        /// <summary>The status reads a seed the service requests stays running for.</summary>
        public int PollsPerSeed { get; set; }

        /// <summary>The status reads a person's seed stays running for.</summary>
        public int PollsPerPersonSeed { get; set; }

        public bool ResetFails { get; set; }

        /// <summary>How long a reset takes on the clock; the API stamps the reset once it is done.</summary>
        public TimeSpan ResetTakes { get; set; }

        /// <summary>The reads of the tenant's status after each reset that fail before one succeeds.</summary>
        public int StatusFailuresAfterReset { get; set; }

        private int _statusFailures;

        /// <summary>The reads of a running seed's status that fail before any succeeds.</summary>
        public int StatusReadFailures { get; set; }

        public int FailedStatusReads { get; private set; }

        /// <summary>The query and time of each seed status read.</summary>
        public List<(string Query, DateTime At)> StatusReads { get; } = [];

        /// <summary>How long each person's seed takes on the clock.</summary>
        public TimeSpan PersonSeedTakes { get; set; }

        /// <summary>
        /// Whether a seed ends given up, after <see cref="DemoClinic.SeedAttempts"/> failures, with the time of an
        /// earlier seed that finished.
        /// </summary>
        public bool SeedGivesUp { get; set; }

        /// <summary>What the tenant holds once the seed running finishes.</summary>
        public Action<FakeDemoApi>? SeedFinishes { get; set; }

        /// <summary>The status reads after a seed request that find no row, as after a reset deleted it.</summary>
        public int MissingRowPolls { get; set; }

        private int _missingRows;

        /// <summary>The value of the newest stored reading.</summary>
        public double NewestMgdl { get; set; } = 120.0;

        /// <summary>The value the first tick posted.</summary>
        public double? FirstTickMgdl { get; private set; }

        /// <summary>The status reads after a seed request before its newest day is stored.</summary>
        public int NewestDayPolls { get; set; }

        private int _newestDayIn;
        private DateTime _seededAt;

        /// <summary>The oldest reading the tenant held when the first tick was posted.</summary>
        public DateTime? OldestAtFirstTick { get; private set; }
        public string? PersonSeedFails { get; set; }
        public List<(string Person, int Days)> PersonSeeds { get; } = [];
        public List<string> Calls { get; } = [];
        public List<DateTime> ResetsAt { get; } = [];
        public List<StatusPatch> StatusPatches { get; } = [];

        public void Readings(DateTime oldest, DateTime newest) => (_oldest, _newest) = (oldest, newest);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            var person = call == Seed
                ? (await request.Content!.ReadFromJsonAsync<SeedRequest>(Json, cancellationToken))
                : null;
            if (person?.Person is { } key)
            {
                call = SeedOf(key);
                lock (PersonSeeds)
                    PersonSeeds.Add((key, person.Days));
            }

            var now = Clock.GetUtcNow().UtcDateTime;
            lock (Calls)
            {
                Calls.Add(call);
                if (call == Reset)
                    ResetsAt.Add(now);
            }

            switch (call)
            {
                case "GET /api/v4/admin/demo/status" when _statusFailures > 0:
                    _statusFailures--;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);

                case "POST /api/v4/admin/demo/provision":
                case "GET /api/v4/admin/demo/status":
                    return Ok(new { tenantId = "demo", isActive = true, lastResetAt = LastResetAt, nextResetAt = NextResetAt, nextVisitorResetAt = NextVisitorResetAt });

                case "GET /api/v4/glucose/sensor":
                    if (FailedReads > 0)
                    {
                        FailedReads--;
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }

                    var query = request.RequestUri.Query;
                    var edge = query.Contains("timestamp_asc") ? _oldest : query.Contains("timestamp_desc") ? _newest : null;
                    var mgdl = edge == _newest ? NewestMgdl : 120.0;
                    return Ok(new { data = edge is { } at ? new object[] { new { mgdl, timestamp = at } } : Array.Empty<object>() });

                case Reset when ResetFails:
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);

                case Reset:
                    Clock.Advance(ResetTakes);
                    LastResetAt = Clock.GetUtcNow().UtcDateTime;
                    _statusFailures = StatusFailuresAfterReset;
                    (_oldest, _newest) = (null, null);
                    return Ok(new { tenantId = "demo" });

                case var seeding when seeding.StartsWith(Seed + " ", StringComparison.Ordinal):
                    Clock.Advance(PersonSeedTakes);
                    PendingPolls = PollsPerPersonSeed;
                    SeedFinishes = null;
                    return person!.Person == PersonSeedFails
                        ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        : Ok(Status(PendingPolls > 0, now));

                case Seed when SeedFails:
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);

                case Seed:
                    (_seededAt, _newestDayIn) = (now, NewestDayPolls);
                    if (_newestDayIn == 0)
                        (_oldest, _newest) = (now.AddDays(-1), now);
                    SeedFinishes = a => a.Readings(now.AddDays(-SeedDays), now);
                    PendingPolls = PollsPerSeed;
                    _missingRows = MissingRowPolls;
                    if (PendingPolls == 0)
                        Finish();
                    return Ok(Status(PendingPolls > 0, now));

                case SeedStatus when PendingPolls > 0 && FailedStatusReads < StatusReadFailures:
                    FailedStatusReads++;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);

                case SeedStatus:
                    lock (StatusReads)
                        StatusReads.Add((request.RequestUri.Query, now));
                    if (_missingRows > 0)
                    {
                        _missingRows--;
                        return Ok(new { pending = false, attempts = 0 });
                    }

                    if (_newestDayIn > 0 && --_newestDayIn == 0)
                        (_oldest, _newest) = (_seededAt.AddDays(-1), _seededAt);
                    var pending = PendingPolls > 0;
                    if (pending && --PendingPolls == 0)
                        Finish();
                    return Ok(Status(pending, now));

                case VisitorReset:
                    VisitorResetCalledAt = now;
                    // A visitor reset can wait on the clinic lock behind a world reset.
                    Clock.Advance(TimeSpan.FromMinutes(5));
                    VisitorResetFinishedAt = Clock.GetUtcNow().UtcDateTime;
                    return new HttpResponseMessage(VisitorResetAnswer);

                case StatusUpdate:
                    var patch = await request.Content!.ReadFromJsonAsync<StatusPatch>(Json, cancellationToken);
                    StatusPatches.Add(patch!);
                    return Ok(new { });

                case Tick:
                    if (!FirstTick.Task.IsCompleted)
                    {
                        OldestAtFirstTick = _oldest;
                        var posted = await request.Content!.ReadFromJsonAsync<JsonElement>(Json, cancellationToken);
                        FirstTickMgdl = posted[0].GetProperty("mgdl").GetDouble();
                    }
                    _oldest ??= now;
                    _newest = now;
                    FirstTick.TrySetResult();
                    return Ok(new { });

                default:
                    return Ok(new { });
            }
        }

        private object Status(bool pending, DateTime now) =>
            pending || !SeedGivesUp
                ? new { pending, gaveUp = false, attempts = 0, lastError = (string?)null, lastCompletedAt = pending ? (DateTime?)null : now }
                : new { pending, gaveUp = true, attempts = DemoClinic.SeedAttempts, lastError = (string?)"boom", lastCompletedAt = (DateTime?)now.AddDays(-1) };

        private void Finish()
        {
            lock (Calls)
                Calls.Add(SeedFinished);
            SeedFinishes?.Invoke(this);
            SeedFinishes = null;
        }

        private static HttpResponseMessage Ok(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: Json) };
    }
}
