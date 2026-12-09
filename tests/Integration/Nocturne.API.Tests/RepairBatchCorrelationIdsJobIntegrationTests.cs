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

        second.Should().Be(new CorrelationIdRepairResult(0, 0, 0, 0, 0));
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

    private async Task StoreStatusesAsync(params (string Id, DateTimeOffset At)[] statuses) =>
        await WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(
                [.. statuses.Select(s => new DeviceStatus
                {
                    Id = s.Id,
                    Device = "openaps://rig",
                    CreatedAt = s.At.UtcDateTime.ToString("o"),
                    Mills = s.At.ToUnixTimeMilliseconds(),
                    OpenAps = new OpenApsStatus { Iob = new OpenApsIobData { Iob = 1.5 } },
                    Pump = new PumpStatus { Reservoir = 120 },
                    Uploader = new UploaderStatus { Battery = 80 },
                })],
                source: "integration-connector");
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
