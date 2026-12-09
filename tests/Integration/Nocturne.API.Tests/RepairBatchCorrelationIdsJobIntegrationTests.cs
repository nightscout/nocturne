using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>repair-batch-correlation-ids</c> job gives each source record that a batch decomposer wrote under
/// one shared correlation id an id of its own, the same in every table the record wrote, and moves the
/// extras row that survived a batch onto its status. The rows are seeded as the batch paths left them: each
/// source record decomposed on its own, then every record stamped with one id.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class RepairBatchCorrelationIdsJobIntegrationTests : ApiIntegrationTestBase
{
    private const string JobName = RepairBatchWideCorrelationIds.JobName;

    private static readonly string[] RepairedTables =
    [
        "aps_snapshots", "pump_snapshots", "uploader_snapshots", "sensor_glucose", "meter_glucose", "calibrations",
        "boluses", "carb_intakes", "bolus_calculations", "device_events", "bg_checks", "notes", "temp_basals",
        "profile_activations",
    ];

    private static readonly string[] ProfileTables =
        ["therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules"];

    private readonly DateTimeOffset _at =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-180).ToUnixTimeMilliseconds());

    public RepairBatchCorrelationIdsJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private TenantContext Main => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    [Fact]
    public void The_job_the_migration_requests_is_registered() =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == JobName)
            .Which.Enrolment.Should().Be(JobEnrolment.OnRequest);

    [Fact]
    public async Task Meals_are_read_one_to_each_meal_again_and_each_keeps_its_own_bolus()
    {
        var (lunch, dinner) = (NewId(), NewId());
        await StoreAsync(Main, Meal(lunch, _at, carbs: 30, insulin: 3), Meal(dinner, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await ShareOneIdAsync(lunch, dinner);
        var merged = await MealsAsync();
        merged.Should().ContainSingle("the shared id reads as one meal");
        merged[0].TotalCarbs.Should().Be(80);

        await RunJobAsync(Main);

        var meals = (await MealsAsync()).OrderBy(m => m.Timestamp).ToList();
        meals.Should().HaveCount(2);
        meals.Select(m => (m.TotalCarbs, m.TotalInsulin)).Should().Equal((30d, 3d), (50d, 5d));
        meals.Select(m => m.Boluses.Length).Should().Equal(1, 1);
    }

    [Fact]
    public async Task The_rows_of_one_source_record_in_different_tables_get_the_same_new_id()
    {
        var (lunch, dinner) = (NewId(), NewId());
        await StoreAsync(Main, Meal(lunch, _at, carbs: 30, insulin: 3), Meal(dinner, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await ShareOneIdAsync(lunch, dinner);
        var before = (await CorrelationsAsync(lunch, dinner)).Select(r => r.CorrelationId).Distinct().Single();

        await RunJobAsync(Main);

        var rows = await CorrelationsAsync(lunch, dinner);
        rows.Select(r => r.Table).Distinct().Should().Contain(["boluses", "carb_intakes"]);
        var byRecord = rows.GroupBy(r => r.LegacyId).ToDictionary(g => g.Key, g => g.Select(r => r.CorrelationId).Distinct().ToList());
        byRecord[lunch].Should().ContainSingle("the bolus and the carbs of a meal are linked");
        byRecord[dinner].Should().ContainSingle();
        byRecord[lunch][0].Should().NotBe(byRecord[dinner][0]).And.NotBe(before);
        byRecord[lunch][0].ToString()[14].Should().Be('7', "a new id is a version 7 uuid");
    }

    [Fact]
    public async Task Readings_written_by_one_upload_get_one_id_each()
    {
        var (first, second, meter) = (NewId(), NewId(), NewId());
        await WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IEntryService>().CreateEntriesAsync(
            [
                new Entry { Id = first, Type = "sgv", Sgv = 110, Mills = _at.ToUnixTimeMilliseconds(), Device = "xDrip" },
                new Entry { Id = second, Type = "sgv", Sgv = 120, Mills = _at.AddMinutes(5).ToUnixTimeMilliseconds(), Device = "xDrip" },
                new Entry { Id = meter, Type = "mbg", Mbg = 100, Mills = _at.AddMinutes(10).ToUnixTimeMilliseconds(), Device = "xDrip" },
            ]);
            return true;
        });
        await ShareOneIdAsync(first, second, meter);

        await RunJobAsync(Main);

        var rows = await CorrelationsAsync(first, second, meter);
        rows.Select(r => r.Table).Distinct().Should().Contain(["sensor_glucose", "meter_glucose"]);
        rows.Select(r => r.CorrelationId).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task A_profiles_stores_keep_the_one_id_they_share()
    {
        var (lunch, dinner) = (NewId(), NewId());
        await StoreAsync(Main, Meal(lunch, _at, carbs: 30, insulin: 3), Meal(dinner, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await ShareOneIdAsync(lunch, dinner);
        await WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IProfileWriteService>().CreateProfilesAsync(
            [
                new Profile
                {
                    Id = NewId(), DefaultProfile = "Default", Units = "mg/dl", EnteredBy = "Loop", StartDate = _at.UtcDateTime.ToString("o"),
                    Store = new Dictionary<string, ProfileData> { ["Default"] = Store(), ["Sport"] = Store() },
                },
            ]);
            return true;
        });
        var before = await ProfileCorrelationsAsync();
        before.Select(r => r.LegacyId).Distinct().Should().HaveCountGreaterThan(1, "the stores differ by legacy id");
        before.Select(r => r.CorrelationId).Distinct().Should().ContainSingle("the stores of one profile share an id");

        await RunJobAsync(Main);

        (await ProfileCorrelationsAsync()).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        var (lunch, dinner) = (NewId(), NewId());
        var (status, later) = (NewId(), NewId());
        await StoreAsync(Main, Meal(lunch, _at, carbs: 30, insulin: 3), Meal(dinner, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await StoreStatusesAsync((status, _at), (later, _at.AddMinutes(5)));
        await ShareOneIdAsync(lunch, dinner, status, later);
        await AddExtrasAsync(await TimestampOfApsAsync(status));
        await RunJobAsync(Main);
        var afterFirst = await SnapshotAsync();

        var second = await RepairAsync(Main);

        second.Should().Be(new CorrelationIdRepairResult(0, 0, 0, 0, 0, 0));
        (await SnapshotAsync()).Should().Equal(afterFirst);
    }

    [Fact]
    public async Task The_extras_row_a_batch_kept_moves_to_the_status_that_carries_its_timestamp()
    {
        var (first, second) = (NewId(), NewId());
        await StoreStatusesAsync((first, _at), (second, _at.AddMinutes(5)));
        await ShareOneIdAsync(first, second);
        var extras = await AddExtrasAsync(await TimestampOfApsAsync(first));

        var result = await RepairAsync(Main);

        var owner = (await QueryAsync("SELECT correlation_id FROM aps_snapshots WHERE legacy_id = @id", r => r.GetGuid(0), ("id", first))).Single();
        var other = (await QueryAsync("SELECT correlation_id FROM aps_snapshots WHERE legacy_id = @id", r => r.GetGuid(0), ("id", second))).Single();
        (await ExtrasCorrelationAsync(extras)).Should().Be(owner).And.NotBe(other);
        result.ExtrasMoved.Should().Be(1);
        result.ExtrasWithoutOwner.Should().Be(0);
        result.ExtrasWithSeveralOwners.Should().Be(0);
    }

    [Fact]
    public async Task An_extras_row_no_status_owns_stays_and_is_counted()
    {
        var (first, second) = (NewId(), NewId());
        await StoreStatusesAsync((first, _at), (second, _at.AddMinutes(5)));
        await ShareOneIdAsync(first, second);
        var batch = (await QueryAsync("SELECT correlation_id FROM aps_snapshots WHERE legacy_id = @id", r => r.GetGuid(0), ("id", first))).Single();
        var extras = await AddExtrasAsync((await TimestampOfApsAsync(first)).AddMinutes(1));

        var result = await RepairAsync(Main);

        (await ExtrasCorrelationAsync(extras)).Should().Be(batch);
        result.ExtrasMoved.Should().Be(0);
        result.ExtrasWithoutOwner.Should().Be(1);
        result.ExtrasWithSeveralOwners.Should().Be(0);
    }

    [Fact]
    public async Task An_extras_row_more_than_one_status_owns_stays_and_is_counted()
    {
        var (first, second) = (NewId(), NewId());
        await StoreStatusesAsync((first, _at), (second, _at.AddMinutes(5)));
        await ExecuteAsync("UPDATE aps_snapshots SET timestamp = (SELECT timestamp FROM aps_snapshots WHERE legacy_id = @first) WHERE legacy_id = @second",
            ("first", first), ("second", second));
        await ShareOneIdAsync(first, second);
        var batch = (await QueryAsync("SELECT correlation_id FROM aps_snapshots WHERE legacy_id = @id", r => r.GetGuid(0), ("id", first))).Single();
        var extras = await AddExtrasAsync(await TimestampOfApsAsync(first));

        var result = await RepairAsync(Main);

        (await ExtrasCorrelationAsync(extras)).Should().Be(batch);
        result.ExtrasMoved.Should().Be(0);
        result.ExtrasWithoutOwner.Should().Be(0);
        result.ExtrasWithSeveralOwners.Should().Be(1);
    }

    [Fact]
    public async Task Only_the_tenant_the_job_runs_for_is_repaired()
    {
        var other = await OtherTenantAsync();
        var (lunch, dinner) = (NewId(), NewId());
        var (otherLunch, otherDinner) = (NewId(), NewId());
        await StoreAsync(Main, Meal(lunch, _at, carbs: 30, insulin: 3), Meal(dinner, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await StoreAsync(other, Meal(otherLunch, _at, carbs: 30, insulin: 3), Meal(otherDinner, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await ShareOneIdAsync(lunch, dinner, otherLunch, otherDinner);

        await RunJobAsync(Main);

        (await CorrelationsAsync(lunch, dinner)).Select(r => r.CorrelationId).Distinct().Should().HaveCount(2);
        (await CorrelationsAsync(otherLunch, otherDinner)).Select(r => r.CorrelationId).Distinct().Should().ContainSingle();

        await RunJobAsync(other);

        (await CorrelationsAsync(otherLunch, otherDinner)).Select(r => r.CorrelationId).Distinct().Should().HaveCount(2);
    }

    [Theory]
    [InlineData("tandem_", null)]
    [InlineData("", "nocturne-remote-connector")]
    public async Task A_connectors_meal_stays_one_meal_with_its_bolus(string prefix, string? dataSource)
    {
        var (key, other) = (NewId(), NewId());
        await StoreAsync(Main, Meal(key, _at, carbs: 30, insulin: 3), Meal(other, _at.AddMinutes(60), carbs: 50, insulin: 5));
        string Linked(string kind) => prefix.Length > 0 ? $"{prefix}{kind}_{key}" : Guid.NewGuid().ToString();
        string[] linked = [Linked("bolus"), Linked("carb"), Linked("boluscalc")];
        foreach (var (table, legacyId) in new[] { ("boluses", linked[0]), ("carb_intakes", linked[1]), ("bolus_calculations", linked[2]) })
            await ExecuteAsync($"UPDATE {table} SET legacy_id = @new, data_source = @source WHERE legacy_id = @id",
                ("new", legacyId), ("source", (object?)dataSource ?? DBNull.Value), ("id", key));
        await ShareOneIdAsync(linked);
        (await CorrelationsAsync(linked)).Select(r => r.LegacyId).Distinct().Should().HaveCountGreaterThan(1, "the halves of the meal have keys of their own");
        var before = await SnapshotAsync();

        var result = await RepairAsync(Main);

        result.Batches.Should().Be(0, "a connector links a meal's halves under one id on purpose");
        (await SnapshotAsync()).Should().Equal(before);
        var meals = await MealsAsync();
        meals.Should().HaveCount(2);
        meals.Single(m => m.TotalCarbs == 30).Boluses.Should().ContainSingle("the meal keeps its bolus");
    }

    [Fact]
    public async Task A_batch_with_one_record_keyed_through_a_connector_is_left_whole()
    {
        var (first, second) = (NewId(), NewId());
        await StoreAsync(Main, Meal(first, _at, carbs: 30, insulin: 3), Meal(second, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await ExecuteAsync("UPDATE carb_intakes SET legacy_id = 'glooko_' || legacy_id WHERE legacy_id = @id", ("id", second));
        await ShareOneIdAsync(first, second, "glooko_" + second);
        var before = await SnapshotAsync();

        (await RepairAsync(Main)).Batches.Should().Be(0);

        (await SnapshotAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task A_nightscout_connectors_batches_are_repaired_whatever_their_data_source()
    {
        var (reading, secondReading, meal, secondMeal, status, secondStatus) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        await WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IEntryService>().CreateEntriesAsync(
            [
                new Entry { Id = reading, Type = "sgv", Sgv = 110, Mills = _at.ToUnixTimeMilliseconds(), Device = "xDrip" },
                new Entry { Id = secondReading, Type = "sgv", Sgv = 120, Mills = _at.AddMinutes(5).ToUnixTimeMilliseconds(), Device = "xDrip" },
            ]);
            return true;
        });
        await StoreAsync(Main, Meal(meal, _at, carbs: 30, insulin: 3), Meal(secondMeal, _at.AddMinutes(60), carbs: 50, insulin: 5));
        await StoreStatusesAsync("nightscout-connector", (status, _at), (secondStatus, _at.AddMinutes(5)));
        string[][] groups = [[reading, secondReading], [meal, secondMeal], [status, secondStatus]];
        foreach (var group in groups)
        {
            await ShareOneIdAsync(group);
            foreach (var table in RepairedTables)
                await ExecuteAsync($"UPDATE {table} SET data_source = 'nightscout-connector' WHERE legacy_id = ANY (@ids)", ("ids", group));
        }

        var result = await RepairAsync(Main);

        result.Batches.Should().Be(3);
        foreach (var group in groups)
            (await CorrelationsAsync(group)).GroupBy(r => r.LegacyId).Select(g => g.Select(r => r.CorrelationId).Distinct().Single())
                .Distinct().Should().HaveCount(2);
        (await MealsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_snapshots_the_nocturne_remote_connector_wrote_under_one_id_are_repaired()
    {
        var (first, second) = (NewId(), NewId());
        await StoreStatusesAsync("nocturne-remote-connector", (first, _at), (second, _at.AddMinutes(5)));
        await ShareOneIdAsync(first, second);

        (await RepairAsync(Main)).Batches.Should().Be(1);

        (await CorrelationsAsync(first, second)).Select(r => r.CorrelationId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_nocturne_remote_meter_glucose_batch_is_repaired_as_the_remotes_crawl_writes_none()
    {
        var (first, second) = (NewId(), NewId());
        await StoreMeterReadingsAsync(first, second);
        await ExecuteAsync("UPDATE meter_glucose SET data_source = 'nocturne-remote-connector' WHERE legacy_id = ANY (@ids)", ("ids", new[] { first, second }));
        await ShareOneIdAsync(first, second);

        (await RepairAsync(Main)).Batches.Should().Be(1);

        (await CorrelationsAsync(first, second)).Select(r => r.CorrelationId).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Repaired_readings_keep_their_stamp_so_history_clients_do_not_download_them_again()
    {
        var (first, second) = (NewId(), NewId());
        await StoreMeterReadingsAsync(first, second);
        await ShareOneIdAsync(first, second);
        var before = await StampsInAsync("meter_glucose", first, second);

        await RunJobAsync(Main);

        (await CorrelationsAsync(first, second)).Select(r => r.CorrelationId).Distinct().Should().HaveCount(2);
        var after = await StampsInAsync("meter_glucose", first, second);
        after[first].Should().Be(before[first]);
        after[second].Should().Be(before[second]);
    }

    [Fact]
    public async Task Repaired_rows_are_stamped_again_so_history_clients_read_them_and_the_others_are_not()
    {
        var (first, second, alone) = (NewId(), NewId(), NewId());
        await StoreAsync(Main, Meal(first, _at, carbs: 30, insulin: 3), Meal(second, _at.AddMinutes(30), carbs: 50, insulin: 5), Meal(alone, _at.AddMinutes(60), carbs: 5, insulin: 1));
        await ShareOneIdAsync(first, second);
        var before = await StampsAsync(first, second, alone);

        await RunJobAsync(Main);

        var after = await StampsAsync(first, second, alone);
        after[first].Should().BeAfter(before[first]);
        after[second].Should().BeAfter(before[second]);
        after[alone].Should().Be(before[alone]);
    }

    [Fact]
    public async Task The_devicestatus_projection_reads_each_status_with_its_own_pump_and_uploader_after_the_repair()
    {
        var (first, second) = (NewId(), NewId());
        await StoreStatusesAsync((first, _at), (second, _at.AddMinutes(5)));
        await ShareOneIdAsync(first, second);

        await RunJobAsync(Main);

        var apsIds = await QueryAsync("SELECT legacy_id, correlation_id FROM aps_snapshots WHERE legacy_id = ANY (@ids)",
            r => (r.GetString(0), r.GetGuid(1)), ("ids", new[] { first, second }));
        var pumpIds = await QueryAsync("SELECT legacy_id, correlation_id FROM pump_snapshots WHERE legacy_id = ANY (@ids)",
            r => (r.GetString(0), r.GetGuid(1)), ("ids", new[] { first, second }));
        var uploaderIds = await QueryAsync("SELECT legacy_id, correlation_id FROM uploader_snapshots WHERE legacy_id = ANY (@ids)",
            r => (r.GetString(0), r.GetGuid(1)), ("ids", new[] { first, second }));
        apsIds.Should().BeEquivalentTo(pumpIds).And.BeEquivalentTo(uploaderIds, "a status's snapshots take one new id");
        apsIds.Select(r => r.Item2).Distinct().Should().HaveCount(2);

        var statuses = await WithTenantScopeAsync(async sp =>
        {
            var service = sp.GetRequiredService<IDeviceStatusService>();
            return (First: await service.GetDeviceStatusByIdAsync(first, default), Second: await service.GetDeviceStatusByIdAsync(second, default));
        });
        (statuses.First!.Pump!.Reservoir, statuses.First.Uploader!.Battery).Should().Be((100d, 90));
        (statuses.Second!.Pump!.Reservoir, statuses.Second.Uploader!.Battery).Should().Be((110d, 80));
    }

    [Fact]
    public async Task The_sensor_state_report_of_a_moved_extras_row_moves_with_it_and_another_stays()
    {
        var (first, second) = (NewId(), NewId());
        await StoreStatusesAsync((first, _at), (second, _at.AddMinutes(5)));
        await ShareOneIdAsync(first, second);
        var at = await TimestampOfApsAsync(first);
        var extras = await AddExtrasAsync(at);
        var batch = await ExtrasCorrelationAsync(extras);
        var moving = await AddSensorStateAsync(batch, at);
        var staying = await AddSensorStateAsync(batch, at.AddMinutes(1));

        var result = await RepairAsync(Main);

        result.SensorStateReportsMoved.Should().Be(1);
        (await ExtrasCorrelationAsync(extras)).Should().NotBe(batch);
        (await SensorStateCorrelationAsync(moving)).Should().Be(await ExtrasCorrelationAsync(extras));
        (await SensorStateCorrelationAsync(staying)).Should().Be(batch);
    }

    [Fact]
    public async Task Batches_are_repaired_across_pages_with_soft_deleted_rows_and_rows_without_a_legacy_id_handled()
    {
        var ids = Enumerable.Range(0, 6).Select(_ => NewId()).ToArray();
        await StoreAsync(Main, [.. ids.Select((id, i) => Meal(id, _at.AddMinutes(10 * i), carbs: 10 + i, insulin: 1 + i))]);
        await ShareOneIdAsync(ids[0], ids[1], ids[2]);
        await ShareOneIdAsync(ids[3], ids[4]);
        await ExecuteAsync("UPDATE boluses SET deleted_at = now() WHERE legacy_id = @id", ("id", ids[1]));
        var unkeyed = await QueryAsync("SELECT id, correlation_id FROM carb_intakes WHERE legacy_id = @id", r => (r.GetGuid(0), r.GetGuid(1)), ("id", ids[2]));
        await ExecuteAsync("UPDATE carb_intakes SET legacy_id = NULL WHERE legacy_id = @id", ("id", ids[2]));

        CorrelationIdRepairResult result;
        await using (var scope = TenantJobScope.Open(Fixture.Services, Main, $"job:{JobName}"))
        {
            var contexts = scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();
            result = await new CorrelationIdRepair(contexts, rowsPerRead: 3, rowsPerRepair: 2).RepairAsync();
        }

        result.Batches.Should().Be(2);
        var rows = await CorrelationsAsync(ids);
        foreach (var id in ids.Where(i => i != ids[2]))
            rows.Where(r => r.LegacyId == id).Select(r => r.CorrelationId).Distinct().Should().ContainSingle("{0} is linked across its tables", id);
        rows.Select(r => r.CorrelationId).Distinct().Should().HaveCount(6, "two batches split into five records, and one meal never shared");
        (await QueryAsync("SELECT correlation_id FROM boluses WHERE legacy_id = @id", r => r.GetGuid(0), ("id", ids[1])))
            .Single().Should().NotBe(unkeyed.Single().Item2, "the soft-deleted bolus is repaired too");
        (await QueryAsync("SELECT correlation_id FROM carb_intakes WHERE id = @id", r => r.GetGuid(0), ("id", unkeyed.Single().Item1)))
            .Single().Should().Be(unkeyed.Single().Item2, "a record with no legacy id keeps its id");
    }

    private sealed record Row(string Table, string LegacyId, Guid CorrelationId);

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private static Treatment Meal(string id, DateTimeOffset at, double carbs, double insulin) => new()
    {
        Id = id,
        EventType = "Meal Bolus",
        Mills = at.ToUnixTimeMilliseconds(),
        Carbs = carbs,
        Insulin = insulin,
        EnteredBy = "AndroidAPS",
    };

    private static ProfileData Store() => new()
    {
        Dia = 4,
        CarbsHr = 20,
        Basal = [new() { Time = "00:00", Value = 0.8 }],
        CarbRatio = [new() { Time = "00:00", Value = 10 }],
        Sens = [new() { Time = "00:00", Value = 50 }],
        TargetLow = [new() { Time = "00:00", Value = 90 }],
        TargetHigh = [new() { Time = "00:00", Value = 120 }],
    };

    private Task StoreStatusesAsync(params (string Id, DateTimeOffset At)[] statuses) =>
        StoreStatusesAsync("nightscout-api-import", statuses);

    private async Task StoreStatusesAsync(string source, params (string Id, DateTimeOffset At)[] statuses) =>
        await WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(
                [.. statuses.Select((s, i) => new DeviceStatus
                {
                    Id = s.Id,
                    Device = "openaps://rig",
                    CreatedAt = s.At.UtcDateTime.ToString("o"),
                    Mills = s.At.ToUnixTimeMilliseconds(),
                    OpenAps = new OpenApsStatus { Iob = new OpenApsIobData { Iob = 1.5 } },
                    Pump = new PumpStatus { Reservoir = 100 + 10 * i },
                    Uploader = new UploaderStatus { Battery = 90 - 10 * i },
                })],
                source: source);
            return true;
        });

    private async Task StoreAsync(TenantContext tenant, params Treatment[] treatments)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(treatments, WriteOrigin.Live, default);
    }

    private async Task<TenantContext> OtherTenantAsync()
    {
        var slug = "correlation-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Correlation");
        return new TenantContext(id, slug, "Correlation", true, false);
    }

    /// <summary>The job as the scheduler runs it: in a scope opened for the tenant, reading as no one.</summary>
    private async Task RunJobAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, $"job:{JobName}");
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().Single(j => j.Name == JobName);
        (await job.RunAsync(new JobRun(tenant, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);
    }

    private async Task<CorrelationIdRepairResult> RepairAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, $"job:{JobName}");
        return await scope.ServiceProvider.GetRequiredService<ICorrelationIdRepair>().RepairAsync();
    }

    private async Task<IReadOnlyList<Nocturne.Core.Models.V4.MealEvent>> MealsAsync() =>
        await WithTenantScopeAsync(sp => sp.GetRequiredService<IMealReadService>()
            .GetMealsAsync(_at.UtcDateTime.AddHours(-1), _at.UtcDateTime.AddHours(4), null));

    private Task StoreMeterReadingsAsync(string first, string second) =>
        WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IEntryService>().CreateEntriesAsync(
            [
                new Entry { Id = first, Type = "mbg", Mbg = 100, Mills = _at.ToUnixTimeMilliseconds(), Device = "xDrip" },
                new Entry { Id = second, Type = "mbg", Mbg = 110, Mills = _at.AddMinutes(5).ToUnixTimeMilliseconds(), Device = "xDrip" },
            ]);
            return true;
        });

    /// <summary>Stamps every record under <paramref name="legacyIds"/> with one id, as a batch decomposer did.</summary>
    private async Task ShareOneIdAsync(params string[] legacyIds)
    {
        var batch = Guid.NewGuid();
        foreach (var table in RepairedTables)
            await ExecuteAsync($"UPDATE {table} SET correlation_id = @batch WHERE legacy_id = ANY (@ids)",
                ("batch", batch), ("ids", legacyIds));
    }

    private async Task<List<Row>> CorrelationsAsync(params string[] legacyIds)
    {
        var rows = new List<Row>();
        foreach (var table in RepairedTables)
            rows.AddRange(await QueryAsync(
                $"SELECT '{table}', legacy_id, correlation_id FROM {table} WHERE legacy_id = ANY (@ids) AND correlation_id IS NOT NULL",
                r => new Row(r.GetString(0), r.GetString(1), r.GetGuid(2)), ("ids", legacyIds)));
        return rows;
    }

    private Task<Dictionary<string, DateTime>> StampsAsync(params string[] legacyIds) => StampsInAsync("boluses", legacyIds);

    private async Task<Dictionary<string, DateTime>> StampsInAsync(string table, params string[] legacyIds) =>
        (await QueryAsync($"SELECT legacy_id, sys_updated_at FROM {table} WHERE legacy_id = ANY (@ids)",
            r => (r.GetString(0), r.GetDateTime(1)), ("ids", legacyIds))).ToDictionary(r => r.Item1, r => r.Item2);

    private async Task<List<Row>> ProfileCorrelationsAsync()
    {
        var rows = new List<Row>();
        foreach (var table in ProfileTables)
            rows.AddRange(await QueryAsync(
                $"SELECT '{table}', legacy_id, correlation_id FROM {table} WHERE tenant_id = @tenant AND correlation_id IS NOT NULL AND legacy_id IS NOT NULL",
                r => new Row(r.GetString(0), r.GetString(1), r.GetGuid(2)), ("tenant", Fixture.TenantId)));
        return rows;
    }

    private async Task<List<string>> SnapshotAsync()
    {
        var rows = new List<string>();
        foreach (var table in RepairedTables.Concat(["device_status_extras", "sensor_state_reports"]))
            rows.AddRange(await QueryAsync($"SELECT id::text || ' ' || correlation_id::text FROM {table} WHERE correlation_id IS NOT NULL ORDER BY id",
                r => table + " " + r.GetString(0)));
        return rows;
    }

    private async Task<DateTime> TimestampOfApsAsync(string legacyId) =>
        (await QueryAsync("SELECT timestamp FROM aps_snapshots WHERE legacy_id = @id", r => r.GetDateTime(0), ("id", legacyId))).Single();

    private async Task<Guid> AddExtrasAsync(DateTime timestamp)
    {
        var id = Guid.NewGuid();
        var batch = (await QueryAsync(
            "SELECT correlation_id FROM aps_snapshots WHERE tenant_id = @tenant AND timestamp = @timestamp",
            r => r.GetGuid(0), ("tenant", Fixture.TenantId), ("timestamp", timestamp))).FirstOrDefault();
        batch = batch == Guid.Empty
            ? (await QueryAsync("SELECT correlation_id FROM aps_snapshots WHERE tenant_id = @tenant ORDER BY timestamp LIMIT 1",
                r => r.GetGuid(0), ("tenant", Fixture.TenantId))).Single()
            : batch;
        await ExecuteAsync(
            """
            INSERT INTO device_status_extras (id, tenant_id, correlation_id, timestamp, extras, sys_created_at, sys_updated_at)
            VALUES (@id, @tenant, @batch, @timestamp, '{"flag":true}'::jsonb, now(), now())
            """,
            ("id", id), ("tenant", Fixture.TenantId), ("batch", batch), ("timestamp", timestamp));
        return id;
    }

    private async Task<Guid> AddSensorStateAsync(Guid batch, DateTime timestamp)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO sensor_state_reports (id, tenant_id, correlation_id, timestamp, reported_field, reported_value, sys_created_at, sys_updated_at)
            VALUES (@id, @tenant, @batch, @timestamp, 'xdripjs', '6', now(), now())
            """,
            ("id", id), ("tenant", Fixture.TenantId), ("batch", batch), ("timestamp", timestamp));
        return id;
    }

    private async Task<Guid> SensorStateCorrelationAsync(Guid id) =>
        (await QueryAsync("SELECT correlation_id FROM sensor_state_reports WHERE id = @id", r => r.GetGuid(0), ("id", id))).Single();

    private async Task<Guid> ExtrasCorrelationAsync(Guid id) =>
        (await QueryAsync("SELECT correlation_id FROM device_status_extras WHERE id = @id", r => r.GetGuid(0), ("id", id))).Single();

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, parameters);
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<Npgsql.NpgsqlDataReader, T> read, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(sql, read, parameters);
    }
}
