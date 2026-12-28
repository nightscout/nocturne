using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Tests.Services.Connectors;

public class TandemRedateCommandTests
{
    private static readonly string Job = ConnectorBackgroundService<TandemConnectorConfiguration>.AuditEndpoint;

    [Fact]
    public void Only_the_verb_as_the_first_argument_invokes_the_command()
    {
        TandemCommands.IsInvoked(["tandem-redate", "--tenant", "a"]).Should().BeTrue();
        TandemCommands.IsInvoked([]).Should().BeFalse();
        TandemCommands.IsInvoked(["--urls", "tandem-redate"]).Should().BeFalse();
    }

    [Fact]
    public void Parses_a_dry_run_with_every_option()
    {
        var (parsed, error) = TandemRedateCommand.Parse(
            ["--tenant", "rhys", "--dry-run", "--pump", "1234567", "--from", "2026-10-01", "--to", "2026-11-30"]);

        error.Should().BeNull();
        parsed.Should().Be(new TandemRedateCommand.Arguments(
            "rhys", new TandemRedateOptions("1234567", new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30), Apply: false)));
    }

    [Theory]
    [InlineData(new[] { "--apply" }, "--tenant is required.")]
    [InlineData(new[] { "--dry-run" }, "--tenant is required.")]
    [InlineData(new[] { "--tenant", "--apply" }, "--tenant needs a value.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--pump" }, "--pump needs a value.")]
    [InlineData(new[] { "--tenant", "rhys" }, "Give exactly one of --dry-run and --apply.")]
    [InlineData(new[] { "--tenant", "rhys", "--dry-run", "--apply" }, "Give exactly one of --dry-run and --apply.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--from", "01/10/2026" }, "--from needs a date as yyyy-MM-dd, not '01/10/2026'.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--from", "2026-11-02", "--to", "2026-11-01" }, "--from is after --to.")]
    [InlineData(new[] { "--tenant", "rhys", "--apply", "--force" }, "Unknown argument '--force'.")]
    public void Refuses_arguments_that_do_not_make_a_run(string[] args, string expected)
    {
        var (parsed, error) = TandemRedateCommand.Parse(args);

        parsed.Should().BeNull();
        error.Should().Be(expected);
    }

    [Fact]
    public void Parses_an_apply_that_moves_the_zone_moves_too()
    {
        var (parsed, error) = TandemRedateCommand.Parse(["--rezone", "--tenant", "rhys", "--apply"]);

        error.Should().BeNull();
        parsed.Should().Be(new TandemRedateCommand.Arguments("rhys", new TandemRedateOptions(null, null, null, Apply: true, Rezone: true)));
    }

    [Fact]
    public void The_report_names_each_set_by_its_pump_time_and_each_stretch_by_how_far_its_clock_ran_ahead()
    {
        var report = new TandemRedateReport(
            Applied: false, Stopped: false, Rezone: false, ZoneSkipped: 0, ZoneLeftDeleted: 0, "<serial>", "<assignment>", "America/New_York (TenantZone)",
            [(new DateOnly(2026, 10, 25), new DateOnly(2026, 12, 4)), (new DateOnly(2026, 12, 30), new DateOnly(2027, 1, 5))],
            [],
            [
                new TandemClockChange(0, 251212, "LID_DATE_CHANGED", TimeSpan.FromDays(64), new DateTime(2026, 10, 28, 21, 53, 10),
                    new DateOnly(2026, 10, 28), new DateOnly(2026, 12, 31), null, null),
                new TandemClockChange(0, 251213, "LID_TIME_CHANGED", new TimeSpan(0, 0, -2, -28, -75), new DateTime(2026, 12, 31, 21, 53, 28),
                    null, null, new TimeOnly(21, 53, 28, 75), new TimeOnly(21, 51)),
                new TandemClockChange(0, 300000, "LID_TIME_CHANGED", null, new DateTime(2026, 11, 20, 9, 0, 0), null, null, null, null),
            ],
            [],
            [],
            [
                new TandemClockStretch(0, 251230, 265374, 3812, new DateTime(2026, 12, 31, 21, 56, 0), new DateTime(2027, 1, 4, 19, 48, 0),
                    new DateTime(2026, 10, 29, 1, 58, 34), new DateTime(2026, 11, 1, 23, 50, 34),
                    TimeSpan.FromDays(64) - new TimeSpan(0, 0, 3, 5, 73), TimeSpan.FromDays(64) + new TimeSpan(0, 0, 56, 54, 927)),
                new TandemClockStretch(0, 347670, 371060, 9000, new DateTime(2026, 11, 23, 9, 30, 0), new DateTime(2026, 11, 29, 11, 0, 0),
                    new DateTime(2026, 11, 23, 15, 29, 22), new DateTime(2026, 11, 29, 16, 59, 22), -new TimeSpan(0, 59, 22), -new TimeSpan(0, 59, 22)),
                new TandemClockStretch(0, 371080, 391622, 7000, new DateTime(2026, 11, 29, 13, 30, 0), new DateTime(2026, 12, 4, 6, 0, 0),
                    new DateTime(2026, 11, 29, 18, 30, 0), new DateTime(2026, 12, 4, 11, 0, 0), null, null),
            ],
            new Dictionary<TandemClockReading, int> { [TandemClockReading.Zone] = 7000, [TandemClockReading.ClockChange] = 12812 },
            0,
            [
                new TandemRedateTable("sensor_glucose", 10, 10,
                    new TandemRedateMoves(1, Move(2027, 1, 1, 2026, 10, 29), Move(2027, 1, 5, 2026, 11, 1)),
                    new TandemRedateMoves(2, Move(2026, 10, 25, 2026, 10, 26), Move(2026, 11, 15, 2026, 11, 16)),
                    0, 0, 0, 0, 0, 0, 1, 0, 0, 0),
                new TandemRedateTable("boluses", 0, 0, TandemRedateMoves.None, TandemRedateMoves.None,
                    0, 0, 0, 0, 0, null, null, null, 0, 0),
                new TandemRedateTable("temp_basals", 11, 12, TandemRedateMoves.None, TandemRedateMoves.None,
                    14, 0, 0, 0, 0, null, null, null, 0, 0, Ended: 13),
            ],
            0, 0);
        var output = new StringWriter();

        TandemRedateCommand.Write(report, "site", output);

        output.ToString().Split(Environment.NewLine).Single(line => line.StartsWith("temp_basals", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Should().StartWith(["temp_basals", "11", "12", "0", "0", "13", "14"]);
        output.ToString().Split(Environment.NewLine).Should().ContainInOrder(
            "Tandem re-date of tenant 'site': DRY RUN, nothing written",
            "Pump dates read: 2026-10-25 to 2026-12-04",
            "Pump dates read: 2026-12-30 to 2027-01-05",
            "Clock changes: 3",
            "  group 0 seq 251212 LID_DATE_CHANGED at pump 2026-10-28 21:53:10: date 2026-10-28 -> 2026-12-31, shift +64.00:00:00",
            "  group 0 seq 251213 LID_TIME_CHANGED at pump 2026-12-31 21:53:28: time 21:53:28.075 -> 21:51:00.000, shift -00:02:28.0750000",
            "  group 0 seq 300000 LID_TIME_CHANGED at pump 2026-11-20 09:00:00: set unreadable, shift unreadable",
            "Clock stretches: 3",
            "  group 0 seq 251230..265374: 3812 events, pump 2026-12-31 21:56:00 to 2027-01-04 19:48:00, "
                + "UTC 2026-10-29 01:58:34 to 2026-11-01 23:50:34, pump clock ahead of the zone by +64d -00:03:05.0730000 "
                + "at its first event, +64d +00:56:54.9270000 at its last (the zone changed its offset within it)",
            "  group 0 seq 347670..371060: 9000 events, pump 2026-11-23 09:30:00 to 2026-11-29 11:00:00, "
                + "UTC 2026-11-23 15:29:22 to 2026-11-29 16:59:22, pump clock ahead of the zone by -00:59:22",
            "  group 0 seq 371080..391622: 7000 events, pump 2026-11-29 13:30:00 to 2026-12-04 06:00:00, "
                + "UTC 2026-11-29 18:30:00 to 2026-12-04 11:00:00, read in the zone",
            "Events read: 19812 (Zone 7000, ClockChange 12812)",
            "  sensor_glucose       clock  first 2027-01-01 00:00:00 -> 2026-10-29 00:00:00; last 2027-01-05 00:00:00 -> 2026-11-01 00:00:00",
            "  sensor_glucose       zone   first 2026-10-25 00:00:00 -> 2026-10-26 00:00:00; last 2026-11-15 00:00:00 -> 2026-11-16 00:00:00");
        output.ToString().Should().Contain(" clock ").And.Contain(" zone ").And.NotContain("boluses              clock");
    }

    [Fact]
    public void A_run_that_moves_zone_moves_says_so_and_names_both_classes_in_its_columns()
    {
        var report = new TandemRedateReport(
            Applied: false, Stopped: false, Rezone: true, ZoneSkipped: 0, ZoneLeftDeleted: 0, "<serial>", "<assignment>", "America/New_York (TenantZone)",
            [], [], [], [], [], [], new Dictionary<TandemClockReading, int>(), 0, [], 0, 0);
        var output = new StringWriter();

        TandemRedateCommand.Write(report, "site", output);

        var lines = output.ToString().Split(Environment.NewLine);
        lines.Should().Contain("Tandem re-date of tenant 'site': DRY RUN, nothing written, zone moves included");
        lines.Single(line => line.StartsWith("table", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Should().Equal(
                "table", "mapped", "stored", "clock", "zone", "ended", "restorable", "zone-restorable", "user-deleted", "unattributed",
                "not-stored", "held-elsewhere", "unmatched", "ahead-before", "ahead-after", "written", "skipped");
    }

    [Fact]
    public void A_run_warns_of_a_set_missing_from_the_clock_changes_and_of_a_set_after_the_newest_event()
    {
        var missing = new TandemClockChange(0, 4000, "LID_TIME_CHANGED", TimeSpan.FromHours(-1), new DateTime(2026, 11, 10, 10, 0, 0),
            null, null, new TimeOnly(10, 0), new TimeOnly(9, 0));
        var later = new TandemClockChange(0, 371071, "LID_TIME_CHANGED", TimeSpan.FromMinutes(59), new DateTime(2026, 11, 29, 12, 0, 10),
            null, null, new TimeOnly(12, 0, 10), new TimeOnly(12, 59, 10));
        var report = new TandemRedateReport(
            Applied: false, Stopped: false, Rezone: false, ZoneSkipped: 0, ZoneLeftDeleted: 0, "<serial>", "<assignment>", "America/New_York (TenantZone)",
            [], [], [missing, later], [missing], [later], [], new Dictionary<TandemClockReading, int>(), 0, [], 0, 0);
        var output = new StringWriter();

        TandemRedateCommand.Write(report, "site", output);

        output.ToString().Split(Environment.NewLine).Should().ContainInOrder(
            "Warning: the clock change at seq 4000, pump 2026-11-10 10:00:00, is in the events but not in the pump's clock "
                + "changes, so the clock is not read across it.",
            "Warning: the clock change at seq 371071, pump 2026-11-29 12:00:10, comes after the newest event read, so the "
                + "events before it are read as if it had not been made. An apply is refused.");
    }

    [Fact]
    public void A_run_warns_of_the_pump_dates_that_were_not_answered()
    {
        var report = new TandemRedateReport(
            Applied: false, Stopped: false, Rezone: false, ZoneSkipped: 0, ZoneLeftDeleted: 0, "<serial>", "<assignment>", "America/New_York (TenantZone)",
            [], [new TandemUnansweredWindow(new DateTime(2026, 3, 29), new DateTime(2026, 4, 25))], [], [], [], [],
            new Dictionary<TandemClockReading, int>(), 0, [], 0, 0);
        var output = new StringWriter();

        TandemRedateCommand.Write(report, "site", output);

        output.ToString().Split(Environment.NewLine).Should().Contain(
            "Warning: Tandem Source did not answer for 2026-03-29 to 2026-04-25. An apply is refused.");
    }

    [Fact]
    public void An_apply_without_rezone_says_how_many_zone_moves_it_did_not_write_and_how_many_rows_it_left_deleted()
    {
        var report = new TandemRedateReport(
            Applied: true, Stopped: false, Rezone: false, ZoneSkipped: 3, ZoneLeftDeleted: 2, "<serial>", "<assignment>", "America/New_York (TenantZone)",
            [], [], [], [], [], [], new Dictionary<TandemClockReading, int>(), 0, [], 0, 0);
        var output = new StringWriter();

        TandemRedateCommand.Write(report, "site", output);

        output.ToString().Split(Environment.NewLine).Should().Contain("Zone moves not written: 3; rows left deleted that --rezone restores: 2.");
        TandemRedateCommand.Write(report with { ZoneSkipped = 0 }, "site", output = new StringWriter());
        output.ToString().Split(Environment.NewLine).Should().Contain("Zone moves not written: 0; rows left deleted that --rezone restores: 2.");
        TandemRedateCommand.Write(report with { ZoneLeftDeleted = 0 }, "site", output = new StringWriter());
        output.ToString().Split(Environment.NewLine).Should().Contain("Zone moves not written: 3; rows left deleted that --rezone restores: 0.");
        TandemRedateCommand.Write(report with { ZoneSkipped = 0, ZoneLeftDeleted = 0 }, "site", output = new StringWriter());
        output.ToString().Should().NotContain("Zone moves not written");
    }

    private static TandemRedateMove Move(int y, int m, int d, int y2, int m2, int d2) =>
        new(new DateTime(y, m, d), new DateTime(y2, m2, d2));

    [Fact]
    public void One_pump_date_may_be_both_the_first_and_the_last()
    {
        var (parsed, error) = TandemRedateCommand.Parse(
            ["--tenant", "rhys", "--apply", "--from", "2026-11-03", "--to", "2026-11-03"]);

        error.Should().BeNull();
        parsed!.Options.From.Should().Be(parsed.Options.To);
    }

    [Fact]
    public async Task An_apply_without_a_tenant_exits_before_reading_anything()
    {
        var output = new StringWriter();

        var exit = await TandemRedateCommand.RunAsync(
            new ServiceCollection().BuildServiceProvider(), ["tandem-redate", "--apply"], output, CancellationToken.None);

        exit.Should().Be(TandemRedateCommand.UsageError);
        output.ToString().Should().Contain("--tenant is required.").And.Contain(TandemRedateCommand.Usage);
    }

    [Fact]
    public async Task An_unknown_tenant_is_unresolved()
    {
        var tenants = new Mock<ITenantRepository>();
        var output = new StringWriter();

        var exit = await TandemRedateCommand.RunAsync(
            Services(tenants.Object, Mock.Of<IJobLedger>(), new FakeTimeProvider()),
            ["tandem-redate", "--tenant", "nobody", "--dry-run"], output, CancellationToken.None);

        exit.Should().Be(TandemRedateCommand.Unresolved);
        output.ToString().Should().Contain("No tenant has the slug 'nobody'.");
    }

    [Fact]
    public async Task An_apply_waits_for_a_running_sync_until_the_wait_is_over_and_then_writes_nothing()
    {
        var tenant = new TenantRecord(Guid.CreateVersion7(), "rhys", "Rhys", IsActive: true, IsDemo: false,
            AllowAccessRequests: false, AllowPublicDocs: false, null, null, null, null, null, null, null, null, null,
            null, null, DateTime.UnixEpoch, DateTime.UnixEpoch, null);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync("rhys", It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.FindAsync(Job, tenant.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobLedgerEntry(Guid.CreateVersion7(), Job, tenant.Id,
                null, null, null, "scheduler:1", DateTimeOffset.UtcNow.AddHours(1), 0, null));
        var time = new FakeTimeProvider();
        var start = time.GetUtcNow();
        var output = new StringWriter();

        var run = TandemRedateCommand.RunAsync(
            Services(tenants.Object, ledger.Object, time),
            ["tandem-redate", "--tenant", "rhys", "--apply"], output, CancellationToken.None);
        output.ToString().Should().Contain("A Tandem sync is running for this tenant.");
        time.Advance(TimeSpan.FromMinutes(10));
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(30));

        exit.Should().Be(TandemRedateCommand.SyncHeld);
        output.ToString().Should().Contain("held its lease for 10 minutes. Nothing was written.");
        ledger.Verify(l => l.TryHoldAsync(
            It.IsAny<string>(), Job, tenant.Id, start.AddMinutes(5), It.IsAny<CancellationToken>()), Times.Once);
        ledger.Verify(l => l.TryHoldAsync(
            It.IsAny<string>(), Job, tenant.Id, start.AddMinutes(15), It.IsAny<CancellationToken>()), Times.Once);
        ledger.Verify(l => l.TryHoldAsync(
            It.IsAny<string>(), Job, tenant.Id, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        ledger.Verify(l => l.ReleaseAsync(It.IsAny<JobLease>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_held_sync_lease_the_ledger_refuses_to_renew_says_it_was_lost()
    {
        var (lines, _) = await LoseTheSyncLeaseAsync(renewal => renewal.ReturnsAsync(false), JobRowHold.Renewal);

        lines.Should().Contain("The Tandem sync lease was lost.");
    }

    [Fact]
    public async Task A_held_sync_lease_the_ledger_cannot_renew_says_it_tries_again_and_then_that_it_ran_out()
    {
        var (lines, extensions) = await LoseTheSyncLeaseAsync(
            renewal => renewal.ThrowsAsync(new TimeoutException("The ledger did not answer.")), JobRowHold.Renewal, JobRowHold.LeaseLength);

        extensions.Should().Be(1);
        lines.Should().ContainInOrder(
            "The Tandem sync lease could not be renewed (The ledger did not answer.). Trying again in a minute.",
            "The Tandem sync lease ran out before it could be renewed.");
    }

    [Fact]
    public async Task A_held_sync_lease_whose_renewal_breaks_says_why()
    {
        var (lines, _) = await LoseTheSyncLeaseAsync(
            renewal => renewal.ThrowsAsync(new InvalidOperationException("The pool is exhausted.")), JobRowHold.Renewal);

        lines.Should().Contain("The Tandem sync lease could not be renewed: The pool is exhausted.");
    }

    [Fact]
    public async Task A_held_sync_lease_the_database_cannot_release_says_it_frees_itself_and_does_not_throw()
    {
        var tenant = Guid.CreateVersion7();
        var lease = new JobLease(Guid.CreateVersion7(), Job, null, null, 0, DateTimeOffset.UnixEpoch, "me:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, tenant, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(lease);
        ledger.Setup(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>())).ThrowsAsync(new LedgerDown());
        var output = new StringWriter();

        var (hold, _) = await TandemRedateCommand.HoldSyncAsync(ledger.Object, tenant, "me", new FakeTimeProvider(), output, CancellationToken.None);
        await hold!.Invoking(h => h.DisposeAsync().AsTask()).Should().NotThrowAsync();

        output.ToString().Should().Contain(
            "The Tandem sync lease could not be released (The database refused.). It frees itself when the lease ends.");
    }

    [Fact]
    public async Task A_held_sync_lease_whose_loss_stops_a_step_that_throws_says_so()
    {
        var tenant = Guid.CreateVersion7();
        var lease = new JobLease(Guid.CreateVersion7(), Job, null, null, 0, DateTimeOffset.UnixEpoch, "me:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, tenant, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(lease);
        ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var time = new FakeTimeProvider();
        var output = new StringWriter();

        var (hold, _) = await TandemRedateCommand.HoldSyncAsync(ledger.Object, tenant, "me", time, output, CancellationToken.None);
        await using (hold)
        {
            var stopped = new TaskCompletionSource();
            hold!.Lost.Register(() => throw new InvalidOperationException("The step could not stop."));
            hold.Lost.Register(stopped.SetResult);
            time.Advance(JobRowHold.Renewal);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        output.ToString().Should().Contain("A step of the Tandem sync stopped by the lost lease failed: ")
            .And.Contain("The step could not stop.").And.NotContain("One or more errors occurred");
    }

    /// <summary>
    /// Holds the sync lease, moves the clock by each of <paramref name="steps"/>, and waits for the hold to be lost.
    /// Each step but the last must make the renewal report a line, which the next step waits for.
    /// </summary>
    private static async Task<(string[] Lines, int Extensions)> LoseTheSyncLeaseAsync(
        Action<Moq.Language.Flow.ISetup<IJobLedger, Task<bool>>> answer, params TimeSpan[] steps)
    {
        var tenant = Guid.CreateVersion7();
        var lease = new JobLease(Guid.CreateVersion7(), Job, null, null, 0, DateTimeOffset.UnixEpoch, "me:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, tenant, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(lease);
        answer(ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())));
        var time = new FakeTimeProvider();
        var output = new ReportedLines();

        var (hold, busy) = await TandemRedateCommand.HoldSyncAsync(ledger.Object, tenant, "me", time, output, CancellationToken.None);
        busy.Should().BeFalse();
        var lost = new TaskCompletionSource();
        await using (hold)
        {
            hold!.Lost.Register(lost.SetResult);
            for (var step = 0; step < steps.Length; step++)
            {
                time.Advance(steps[step]);
                if (step < steps.Length - 1)
                    await output.ReportAsync(step + 1);
            }

            await lost.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        return (output.Lines, ledger.Invocations.Count(i => i.Method.Name == nameof(IJobLedger.ExtendLeaseAsync)));
    }

    /// <summary>Output that can be waited on for the number of lines written to it.</summary>
    private sealed class ReportedLines : StringWriter
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _written = new(0);
        private int _waitedFor;

        public string[] Lines
        {
            get
            {
                lock (_gate)
                    return ToString().Split(NewLine);
            }
        }

        public override void WriteLine(string? value)
        {
            lock (_gate)
                base.WriteLine(value);
            _written.Release();
        }

        public async Task ReportAsync(int count)
        {
            for (; _waitedFor < count; _waitedFor++)
                (await _written.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("the renewal reports each step before the clock moves again");
        }
    }

    private static ServiceProvider Services(ITenantRepository tenants, IJobLedger ledger, TimeProvider time) =>
        new ServiceCollection()
            .AddSingleton(tenants)
            .AddSingleton(ledger)
            .AddSingleton(time)
            .BuildServiceProvider();
}
