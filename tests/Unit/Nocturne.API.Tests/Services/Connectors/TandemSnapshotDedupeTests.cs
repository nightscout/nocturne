using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.API.Services.Jobs;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

public class TandemSnapshotDedupeTests
{
    private static readonly DateTime Noon = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Evening = new(2026, 12, 4, 18, 0, 0, DateTimeKind.Utc);

    private static PumpSnapshot Row(DateTime at, int minute, string? legacyId = null, double reservoir = 100) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        UtcOffset = -300,
        DataSource = "tconnectsync-connector",
        LegacyId = legacyId,
        SyncIdentifier = legacyId,
        CorrelationId = Guid.CreateVersion7(),
        CreatedAt = Noon.AddDays(1).AddMinutes(minute),
        ModifiedAt = Noon.AddDays(1).AddMinutes(minute),
        Reservoir = reservoir,
        BatteryPercent = 80,
    };

    [Fact]
    public void A_status_with_a_keyed_row_keeps_it_and_every_row_without_an_id_is_a_copy()
    {
        var keyed = Row(Noon, minute: 30, legacyId: "tandem_pumpstatus_7_1");
        var copies = new[] { Row(Noon, minute: 0), Row(Noon, minute: 10) };

        var (report, deleted) = TandemSnapshotDedupe.Plan([copies[1], keyed, copies[0]]);

        deleted.Should().BeEquivalentTo(copies.Select(row => row.Id));
        report.Should().Match<TandemSnapshotDedupeReport>(r =>
            r.Read == 3 && r.Keyed == 1 && r.Statuses == 1 && r.KeptKeyed == 1 && r.KeptEarliest == 0
            && r.CopiesOfKeyed == 2 && r.CopiesOfEarliest == 0 && r.Copies == 2 && r.Differing.Count == 0
            && !r.Applied && !r.Stopped && r.Deleted == 0);
    }

    [Fact]
    public void A_status_with_no_keyed_row_keeps_its_earliest_stored_row()
    {
        var earliest = Row(Evening, minute: 0);
        var later = new[] { Row(Evening, minute: 20), Row(Evening, minute: 40) };

        var (report, deleted) = TandemSnapshotDedupe.Plan([later[1], earliest, later[0]]);

        deleted.Should().BeEquivalentTo(later.Select(row => row.Id));
        report.Should().Match<TandemSnapshotDedupeReport>(r =>
            r.Statuses == 1 && r.KeptKeyed == 0 && r.KeptEarliest == 1 && r.CopiesOfKeyed == 0 && r.CopiesOfEarliest == 2);
    }

    [Fact]
    public void Rows_stored_at_once_are_told_apart_by_their_ids()
    {
        var first = Row(Evening, minute: 0);
        var second = Row(Evening, minute: 0);
        var (earlier, later) = first.Id.CompareTo(second.Id) < 0 ? (first, second) : (second, first);

        var (_, deleted) = TandemSnapshotDedupe.Plan([later, earlier]);

        deleted.Should().Equal(later.Id);
    }

    [Fact]
    public void Rows_at_one_time_whose_values_differ_are_listed_and_none_is_deleted_for_another()
    {
        var keyed = Row(Noon, minute: 0, legacyId: "tandem_pumpstatus_7_1");
        var other = Row(Noon, minute: 10, reservoir: 90);
        var copyOfOther = Row(Noon, minute: 20, reservoir: 90);

        var (report, deleted) = TandemSnapshotDedupe.Plan([keyed, other, copyOfOther]);

        deleted.Should().Equal(copyOfOther.Id);
        report.Differing.Should().Equal(new TandemSnapshotTime(Noon, Rows: 3, Values: 2));
        report.Should().Match<TandemSnapshotDedupeReport>(r =>
            r.Statuses == 2 && r.KeptKeyed == 1 && r.KeptEarliest == 1 && r.CopiesOfKeyed == 0 && r.CopiesOfEarliest == 1);
    }

    [Fact]
    public void Times_whose_values_differ_are_listed_earliest_first()
    {
        var (report, _) = TandemSnapshotDedupe.Plan(
            [Row(Evening, minute: 0), Row(Evening, minute: 1, reservoir: 90), Row(Noon, minute: 2), Row(Noon, minute: 3, reservoir: 80)]);

        report.Differing.Select(time => time.Timestamp).Should().Equal(Noon, Evening);
    }

    [Fact]
    public void The_ids_the_store_and_each_run_give_a_row_do_not_make_its_values_differ()
    {
        var first = Row(Noon, minute: 0);
        var second = Row(Noon, minute: 10);
        second.CorrelationId.Should().NotBe(first.CorrelationId!.Value);

        var (report, deleted) = TandemSnapshotDedupe.Plan([first, second]);

        deleted.Should().Equal(second.Id);
        report.Differing.Should().BeEmpty();
    }

    [Fact]
    public void Statuses_at_different_times_are_planned_apart_and_a_planned_set_deletes_nothing_more()
    {
        var noon = new[] { Row(Noon, minute: 0), Row(Noon, minute: 10) };
        var evening = new[] { Row(Evening, minute: 0, legacyId: "tandem_pumpstatus_7_2"), Row(Evening, minute: 10) };

        var (report, deleted) = TandemSnapshotDedupe.Plan([.. noon, .. evening]);
        var (again, none) = TandemSnapshotDedupe.Plan([noon[0], evening[0]]);

        deleted.Should().BeEquivalentTo([noon[1].Id, evening[1].Id]);
        report.Should().Match<TandemSnapshotDedupeReport>(r => r.Statuses == 2 && r.KeptKeyed == 1 && r.KeptEarliest == 1);
        none.Should().BeEmpty();
        again.Should().Match<TandemSnapshotDedupeReport>(r => r.Statuses == 2 && r.Copies == 0);
    }

    private static readonly TenantRecord Tenant = new(Guid.CreateVersion7(), "rhys", "Rhys", IsActive: true, IsDemo: false,
        AllowAccessRequests: false, AllowPublicDocs: false, null, null, null, null, null, null, null, null, null,
        null, null, DateTime.UnixEpoch, DateTime.UnixEpoch, null);

    private static readonly string Job = ConnectorBackgroundService<TandemConnectorConfiguration>.AuditEndpoint;

    private sealed class Store
    {
        public Mock<IPumpSnapshotRepository> Snapshots { get; } = new();
        public Mock<IDeviceStatusService> Statuses { get; } = new();

        public Store(params PumpSnapshot[] rows)
        {
            Snapshots.Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, TandemRedate.Source,
                    1000, It.IsAny<int>(), false, It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime? _, DateTime? _, string? _, string? _, int limit, int offset, bool _, CancellationToken _) =>
                    rows.Skip(offset).Take(limit));
            Statuses.Setup(s => s.DeleteDeviceStatusHereAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        }

        public TandemSnapshotDedupe Dedupe => new(Snapshots.Object, Statuses.Object);
    }

    [Fact]
    public async Task A_run_reads_every_page_of_the_tandem_snapshots_in_the_dates()
    {
        var rows = Enumerable.Range(0, 1001).Select(i => Row(Noon.AddMinutes(i), minute: 0)).ToArray();
        var store = new Store(rows);

        var report = await store.Dedupe.RunAsync(
            new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 5), apply: false, CancellationToken.None, CancellationToken.None);

        report.Read.Should().Be(1001);
        report.Statuses.Should().Be(1001);
        var from = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateOnly(2026, 12, 5).ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        foreach (var offset in new[] { 0, 1000 })
            store.Snapshots.Verify(r => r.GetAsync(from, to, null, TandemRedate.Source, 1000, offset, false, It.IsAny<CancellationToken>()), Times.Once);
        store.Snapshots.Verify(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task A_dry_run_deletes_nothing_and_an_apply_counts_the_copies_whose_status_it_deleted()
    {
        var kept = Row(Noon, minute: 0);
        var copies = new[] { Row(Noon, minute: 1), Row(Noon, minute: 2) };
        var store = new Store([kept, .. copies]);
        store.Statuses.Setup(s => s.DeleteDeviceStatusHereAsync(copies[1].Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var dryRun = await store.Dedupe.RunAsync(null, null, apply: false, CancellationToken.None, CancellationToken.None);
        store.Statuses.Verify(s => s.DeleteDeviceStatusHereAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        var applied = await store.Dedupe.RunAsync(null, null, apply: true, CancellationToken.None, CancellationToken.None);

        dryRun.Should().Match<TandemSnapshotDedupeReport>(r => !r.Applied && r.Copies == 2 && r.Deleted == 0);
        applied.Should().Match<TandemSnapshotDedupeReport>(r => r.Applied && !r.Stopped && r.Copies == 2 && r.Deleted == 1);
        foreach (var copy in copies)
            store.Statuses.Verify(s => s.DeleteDeviceStatusHereAsync(copy.Id.ToString(), It.IsAny<CancellationToken>()), Times.Once);
        store.Statuses.Verify(s => s.DeleteDeviceStatusHereAsync(kept.Id.ToString(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_apply_told_to_stop_deletes_nothing_more_and_says_so()
    {
        var store = new Store(Row(Noon, minute: 0), Row(Noon, minute: 1));

        var report = await store.Dedupe.RunAsync(null, null, apply: true, new CancellationToken(canceled: true), CancellationToken.None);

        report.Should().Match<TandemSnapshotDedupeReport>(r => r.Applied && r.Stopped && r.Copies == 1 && r.Deleted == 0);
        store.Statuses.Verify(s => s.DeleteDeviceStatusHereAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ServiceProvider Services(Store store, IJobLedger ledger, TimeProvider time)
    {
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync("rhys", It.IsAny<CancellationToken>())).ReturnsAsync(Tenant);
        return new ServiceCollection()
            .AddSingleton(tenants.Object)
            .AddSingleton(ledger)
            .AddSingleton(time)
            .AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor())
            .AddScoped(_ => store.Dedupe)
            .BuildServiceProvider();
    }

    private static Mock<IJobLedger> Ledger(JobLease? lease)
    {
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync(It.IsAny<string>(), Job, Tenant.Id, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        return ledger;
    }

    private static JobLease Lease() =>
        new(Guid.CreateVersion7(), Job, Tenant.ToContext(), null, 0, DateTimeOffset.UnixEpoch, "service:tandem-dedupe-snapshots:1");

    [Fact]
    public async Task The_verb_dry_runs_without_the_lease_and_applies_holding_it()
    {
        var store = new Store(Row(Noon, minute: 0), Row(Noon, minute: 1));
        var lease = Lease();
        var ledger = Ledger(lease);
        var dryOutput = new StringWriter();
        var applyOutput = new StringWriter();

        var dryRun = await TandemCommands.RunAsync(
            Services(store, ledger.Object, new FakeTimeProvider()), ["tandem-dedupe-snapshots", "--tenant", "rhys"], dryOutput, CancellationToken.None);
        ledger.Verify(l => l.TryHoldAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
        var applied = await TandemCommands.RunAsync(
            Services(store, ledger.Object, new FakeTimeProvider()), ["tandem-dedupe-snapshots", "--tenant", "rhys", "--apply"], applyOutput, CancellationToken.None);

        (dryRun, applied).Should().Be((TandemRedateCommand.Succeeded, TandemRedateCommand.Succeeded));
        dryOutput.ToString().Should().Contain("Tandem pump snapshot copies of tenant 'rhys': DRY RUN, nothing deleted")
            .And.Contain("Stored dates: first to last")
            .And.Contain("Copies without a legacy id: 1").And.NotContain("Deleted:");
        applyOutput.ToString().Should().Contain("APPLIED").And.Contain("Deleted: 1");
        ledger.Verify(l => l.TryHoldAsync("service:tandem-dedupe-snapshots", Job, Tenant.Id, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task An_apply_waits_for_a_running_sync_until_the_wait_is_over_and_then_deletes_nothing()
    {
        var store = new Store(Row(Noon, minute: 0), Row(Noon, minute: 1));
        var ledger = Ledger(null);
        ledger.Setup(l => l.FindAsync(Job, Tenant.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobLedgerEntry(Guid.CreateVersion7(), Job, Tenant.Id, null, null, null, "scheduler:1", null, 0, null));
        var time = new FakeTimeProvider();
        var output = new StringWriter();

        var run = TandemCommands.RunAsync(
            Services(store, ledger.Object, time), ["tandem-dedupe-snapshots", "--tenant", "rhys", "--apply"], output, CancellationToken.None);
        time.Advance(TandemRedateCommand.LeaseWait);
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(30));

        exit.Should().Be(TandemRedateCommand.SyncHeld);
        output.ToString().Should().Contain("The Tandem sync of 'rhys' held its lease for 10 minutes. Nothing was deleted.");
        store.Statuses.Verify(s => s.DeleteDeviceStatusHereAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_apply_whose_lease_is_lost_stops_and_exits_so()
    {
        var store = new Store();
        var ledger = Ledger(Lease());
        ledger.Setup(l => l.ExtendLeaseAsync(It.IsAny<JobLease>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var time = new FakeTimeProvider();
        var output = new StringWriter();
        var reading = new TaskCompletionSource();
        var lost = new TaskCompletionSource();
        store.Snapshots.Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, TandemRedate.Source,
                1000, 0, false, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                reading.SetResult();
                await lost.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return [Row(Noon, minute: 0), Row(Noon, minute: 1)];
            });

        var run = TandemCommands.RunAsync(
            Services(store, ledger.Object, time), ["tandem-dedupe-snapshots", "--tenant", "rhys", "--apply"], output, CancellationToken.None);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(JobRowHold.Renewal);
        while (!output.ToString().Contains("The Tandem sync lease was lost."))
            await Task.Delay(10);
        lost.SetResult();
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(30));

        exit.Should().Be(TandemRedateCommand.LeaseLost);
        output.ToString().Should().Contain("so the apply stopped before its next delete.").And.Contain("Deleted: 0");
        store.Statuses.Verify(s => s.DeleteDeviceStatusHereAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Bad_arguments_print_the_verbs_usage_and_an_unknown_tenant_is_unresolved()
    {
        var store = new Store();
        var usage = new StringWriter();
        var unknown = new StringWriter();

        var bad = await TandemCommands.RunAsync(
            Services(store, Mock.Of<IJobLedger>(), new FakeTimeProvider()), ["tandem-dedupe-snapshots", "--rezone"], usage, CancellationToken.None);
        var nobody = await TandemCommands.RunAsync(
            Services(store, Mock.Of<IJobLedger>(), new FakeTimeProvider()), ["tandem-dedupe-snapshots", "--tenant", "nobody"], unknown, CancellationToken.None);

        bad.Should().Be(TandemRedateCommand.UsageError);
        usage.ToString().Should().Contain("Unknown argument '--rezone'.").And.Contain(TandemDedupeSnapshotsCommand.Usage);
        nobody.Should().Be(TandemRedateCommand.Unresolved);
        unknown.ToString().Should().Contain("No tenant has the slug 'nobody'.");
    }

    [Fact]
    public void Parses_a_dry_run_by_default_and_an_apply_with_dates()
    {
        TandemDedupeSnapshotsCommand.Parse(["--tenant", "rhys"]).Should().Be(
            (new TandemDedupeSnapshotsCommand.Arguments("rhys", null, null, Apply: false), (string?)null));
        TandemDedupeSnapshotsCommand.Parse(["--tenant", "rhys", "--dry-run"]).Parsed!.Apply.Should().BeFalse();
        TandemDedupeSnapshotsCommand.Parse(["--apply", "--tenant", "rhys", "--from", "2026-11-01", "--to", "2026-12-04"]).Should().Be(
            (new TandemDedupeSnapshotsCommand.Arguments("rhys", new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 4), Apply: true),
                (string?)null));
    }

    [Theory]
    [InlineData(new[] { "--apply" }, "--tenant is required.")]
    [InlineData(new[] { "--tenant", "rhys", "--dry-run", "--apply" }, "Give at most one of --dry-run and --apply.")]
    [InlineData(new[] { "--tenant", "rhys", "--pump", "1234567" }, "Unknown argument '--pump'.")]
    [InlineData(new[] { "--tenant", "rhys", "--rezone" }, "Unknown argument '--rezone'.")]
    [InlineData(new[] { "--tenant", "rhys", "--from", "2026-12-05", "--to", "2026-12-04" }, "--from is after --to.")]
    [InlineData(new[] { "--tenant", " " }, "--tenant is required.")]
    public void Refuses_arguments_that_do_not_make_a_run(string[] args, string expected)
    {
        var (parsed, error) = TandemDedupeSnapshotsCommand.Parse(args);

        parsed.Should().BeNull();
        error.Should().Be(expected);
    }

    [Fact]
    public async Task Each_verb_runs_its_own_command()
    {
        var redate = new StringWriter();
        var dedupe = new StringWriter();

        await TandemCommands.RunAsync(new ServiceCollection().BuildServiceProvider(), ["tandem-redate", "--apply"], redate, CancellationToken.None);
        await TandemCommands.RunAsync(new ServiceCollection().BuildServiceProvider(), ["tandem-dedupe-snapshots", "--apply"], dedupe, CancellationToken.None);

        redate.ToString().Should().Contain(TandemRedateCommand.Usage).And.NotContain(TandemDedupeSnapshotsCommand.Usage);
        dedupe.ToString().Should().Contain(TandemDedupeSnapshotsCommand.Usage).And.NotContain(TandemRedateCommand.Usage);
    }

    [Fact]
    public void Either_verb_as_the_first_argument_invokes_a_command()
    {
        TandemCommands.IsInvoked(["tandem-dedupe-snapshots", "--tenant", "a"]).Should().BeTrue();
        TandemCommands.IsInvoked(["--tenant", "tandem-dedupe-snapshots"]).Should().BeFalse();
    }

    [Fact]
    public void The_report_names_each_time_whose_values_differ_and_what_an_apply_deleted()
    {
        var report = new TandemSnapshotDedupeReport(
            Applied: true, Stopped: false, Read: 6, Keyed: 1, Statuses: 3, KeptKeyed: 1, KeptEarliest: 2,
            CopiesOfKeyed: 2, CopiesOfEarliest: 1, [new TandemSnapshotTime(Noon, Rows: 3, Values: 2)], Deleted: 3);
        var output = new StringWriter();

        TandemDedupeSnapshotsCommand.Write(
            report, new TandemDedupeSnapshotsCommand.Arguments("rhys", new DateOnly(2026, 11, 1), null, Apply: true), output);

        output.ToString().Split(Environment.NewLine).Should().ContainInOrder(
            "Tandem pump snapshot copies of tenant 'rhys': APPLIED",
            "Pump snapshots read: 6 (1 with a legacy id)",
            "Statuses: 3",
            "  kept as their row with a legacy id: 1",
            "  kept as their earliest stored row: 2",
            "Copies without a legacy id: 3",
            "  of a status with a row that has a legacy id: 2",
            "  of an earlier stored row of their status: 1",
            "Times holding snapshots whose values differ (none deleted for another): 1",
            "  2026-12-04 12:00:00: 3 rows, 2 sets of values",
            "Deleted: 3");
        output.ToString().Should().Contain("Stored dates: 2026-11-01 to last");
    }
}
