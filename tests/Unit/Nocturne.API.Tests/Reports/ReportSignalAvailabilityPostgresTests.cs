using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// Signal availability on PostgreSQL under the runtime role and Row Level Security: a signal has data only from the
/// sources the caller holds the scopes of, a history-clamped caller learns nothing older than the last 24 hours, and a
/// tenant sees only its own rows.
/// </summary>
[Trait("Category", "Integration")]
public class ReportSignalAvailabilityPostgresTests(ReportSignalAvailabilityPostgresTests.Database database)
    : IClassFixture<ReportSignalAvailabilityPostgresTests.Database>
{
    [Theory]
    [InlineData("UTC", 0)]
    [InlineData("UTC", 1)]
    [InlineData("Europe/Amsterdam", 0)]
    [InlineData("Europe/Amsterdam", 1)]
    [InlineData("America/New_York", 0)]
    [InlineData("America/New_York", 1)]
    public async Task Estimate_availability_and_dataset_agree_at_a_local_midnight(string zoneId, int minutesAfterMidnight)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var localEnd = new DateTime(2026, 1, 1, 0, minutesAfterMidnight, 0, DateTimeKind.Unspecified);
        var end = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone));
        await using var context = new NocturneDbContext(database.Options) { TenantId = database.Other };
        var factory = context.AsFactory();
        var overview = new Mock<Nocturne.Core.Contracts.Analytics.IDataOverviewService>();
        overview.Setup(o => o.GetEHbA1cTimelineAsync(It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((int year, string? _, CancellationToken _) => new Nocturne.Core.Models.Services.EHbA1cTimelineResponse
            {
                Points = year == 2026 ? [new Nocturne.Core.Models.Services.EHbA1cPoint { Date = "2026-01-01", EstimatedA1cPercent = 7 }] : [],
            });
        var granted = new HashSet<string> { Scope.GlucoseRead };
        var availability = new ReportSignalAvailability(ReportSpecValidatorTests.Registry, factory, Repositories(factory),
            new RecordDatasetTests.FixedTime(end), Clock(zone), overview.Object);
        var presence = await availability.ForRangeAsync(24, granted, false, CancellationToken.None);
        using var provider = new ServiceCollection().AddSingleton(overview.Object).BuildServiceProvider();
        var request = new ReportDatasetRequest(new EHbA1cParameters(), ReportPanelKind.Chart, end.AddHours(-24), end,
            false, granted, provider, new ReportReadLog(), Zone: zone);
        var dataset = await new EHbA1cDataset().RunAsync(request, CancellationToken.None);

        presence.Signals.Single(s => s.Signal == "eHbA1c").State.Should().Be(
            minutesAfterMidnight == 0 ? ReportSignalAvailability.None : ReportSignalAvailability.Data);
        dataset.Rows.Should().HaveCount(minutesAfterMidnight == 0 ? 0 : 1);
    }

    [Fact]
    public async Task Glucose_is_data_for_a_signal_only_with_a_value()
    {
        async Task<List<string>> SignalsOfAsync(Guid tenant)
        {
            await using var context = new NocturneDbContext(database.Options) { TenantId = tenant };
            var factory = context.AsFactory();
            var presence = await new ReportSignalAvailability(
                    ReportSpecValidatorTests.Registry, factory, Repositories(factory), TimeProvider.System, Clock(TimeZoneInfo.Utc),
                    Mock.Of<Nocturne.Core.Contracts.Analytics.IDataOverviewService>())
                .ForRangeAsync(24, new HashSet<string>(Everything), false, CancellationToken.None);
            return [.. presence.Signals.Where(s => s.State == ReportSignalAvailability.Data).Select(s => s.Signal)];
        }

        (await SignalsOfAsync(database.Valued)).Should().Contain(["glucose", "bgChecks", "meterGlucose"]);
        (await SignalsOfAsync(database.Valueless)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_lookback_estimate_is_available_without_recent_source_rows_but_not_with_clamped_history()
    {
        await using var context = new NocturneDbContext(database.Options) { TenantId = database.Tenant };
        var factory = context.AsFactory();
        var overview = new Mock<Nocturne.Core.Contracts.Analytics.IDataOverviewService>();
        overview.Setup(o => o.GetEHbA1cTimelineAsync(It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Nocturne.Core.Models.Services.EHbA1cTimelineResponse
            {
                Points = [new Nocturne.Core.Models.Services.EHbA1cPoint { Date = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), EstimatedA1cPercent = 7 }],
            });
        var availability = new ReportSignalAvailability(ReportSpecValidatorTests.Registry, factory, Repositories(factory), TimeProvider.System, Clock(TimeZoneInfo.Utc), overview.Object);
        var granted = new HashSet<string> { Scope.GlucoseRead };
        var open = await availability.ForRangeAsync(24, granted, false, CancellationToken.None);
        open.Signals.Single(s => s.Signal == "eHbA1c").State.Should().Be(ReportSignalAvailability.Data);
        var reads = overview.Invocations.Count;
        var clamped = await availability.ForRangeAsync(24, granted, true, CancellationToken.None);
        clamped.Signals.Single(s => s.Signal == "eHbA1c").State.Should().Be(ReportSignalAvailability.None);
        overview.Invocations.Count.Should().Be(reads);
    }
    private static readonly string[] Everything = ReportCatalogueTests.AllScopes;

    public sealed class Database() : MigratedDatabase("report_availability")
    {
        /// <summary>A loop snapshot two hours ago, a profile activation an hour ago and one glucose reading three days ago.</summary>
        public Guid Tenant { get; private set; }

        /// <summary>No rows.</summary>
        public Guid Other { get; private set; }

        /// <summary>One reading at <see cref="At"/> with a trend rate and noise.</summary>
        public Guid Edges { get; private set; }

        /// <summary>One reading at <see cref="At"/> with neither a trend rate nor noise.</summary>
        public Guid Bare { get; private set; }

        /// <summary>One reading at <see cref="At"/>, under a data exclusion span.</summary>
        public Guid Excluded { get; private set; }

        /// <summary>A reading, a BG check and a finger stick at <see cref="At"/>, each without a value.</summary>
        public Guid Valueless { get; private set; }

        /// <summary>The same three, each with a value.</summary>
        public Guid Valued { get; private set; }

        /// <summary>The time of the edge readings, two hours ago at a whole second.</summary>
        public DateTime At { get; } = DateTime.UnixEpoch.AddSeconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());

        /// <summary>
        /// A heart rate, a step count, a body weight with no body fat, a sleep session with a stage and a sample, and a
        /// do-not-disturb window, each an hour ago: the sources read through their own repositories.
        /// </summary>
        public Guid Modules { get; private set; }

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            Tenant = await TenantAsync();
            Other = await TenantAsync();
            Modules = await TenantAsync();
            Edges = await TenantAsync();
            Bare = await TenantAsync();
            Excluded = await TenantAsync();
            Valueless = await TenantAsync();
            Valued = await TenantAsync();
            await GlucoseAtAsync(Valueless, 0);
            await GlucoseAtAsync(Valued, 110);
            await ReadingAtAsync(Edges, trendRate: 1.5, noise: 1);
            await ReadingAtAsync(Bare, trendRate: null, noise: null);
            await ReadingAtAsync(Excluded, trendRate: 1.5, noise: 1);
            await using (var spans = new NocturneDbContext(Options) { TenantId = Excluded })
            {
                spans.StateSpans.Add(new StateSpanEntity
                {
                    Id = Guid.CreateVersion7(),
                    Category = nameof(StateSpanCategory.DataExclusion),
                    State = nameof(DataExclusionState.SensorError),
                    StartTimestamp = At.AddMinutes(-1),
                    EndTimestamp = At.AddMinutes(1),
                });
                await spans.SaveChangesAsync();
            }

            var now = DateTime.UtcNow;
            await using (var modules = new NocturneDbContext(Options) { TenantId = Modules })
            {
                var hourAgo = now.AddHours(-1);
                modules.HeartRates.Add(new HeartRateEntity { Id = Guid.CreateVersion7(), Timestamp = hourAgo, Bpm = 60 });
                modules.StepCounts.Add(new StepCountEntity { Id = Guid.CreateVersion7(), Timestamp = hourAgo, Metric = 100 });
                modules.BodyWeights.Add(new BodyWeightEntity
                {
                    Id = Guid.CreateVersion7(),
                    Mills = new DateTimeOffset(hourAgo).ToUnixTimeMilliseconds(),
                    WeightKg = 70,
                });
                var session = new SleepSessionEntity
                {
                    Id = Guid.CreateVersion7(),
                    StartTime = hourAgo.AddHours(-1),
                    EndTime = hourAgo,
                    Type = "Overnight",
                    DetectionMethod = "Auto",
                    Source = "Fitbit",
                };
                modules.SleepSessions.Add(session);
                modules.SleepStages.Add(new SleepStageEntity
                {
                    Id = Guid.CreateVersion7(),
                    SleepSessionId = session.Id,
                    StartTime = session.StartTime,
                    EndTime = session.EndTime,
                    Stage = "Deep",
                });
                modules.SleepBiometricSamples.Add(new SleepBiometricSampleEntity
                {
                    Id = Guid.CreateVersion7(),
                    SleepSessionId = session.Id,
                    Timestamp = hourAgo.AddMinutes(-5),
                    HeartRate = 55,
                });
                modules.DndWindows.Add(new DndWindowEntity
                {
                    Id = Guid.CreateVersion7(),
                    Scope = Nocturne.Core.Models.Alerts.DndScope.All,
                    StartedAt = hourAgo,
                    CreatedAt = hourAgo,
                });
                await modules.SaveChangesAsync();
            }
            await using var seed = new NocturneDbContext(Options) { TenantId = Tenant };
            seed.ApsSnapshots.Add(new ApsSnapshotEntity { Id = Guid.CreateVersion7(), Timestamp = now.AddHours(-2), AidAlgorithm = "OpenAps" });
            seed.ProfileActivations.Add(new ProfileActivationEntity
            {
                Id = Guid.CreateVersion7(),
                Timestamp = now.AddHours(-1),
                Phase = "Requested",
                Origin = "Uploader",
                BaseProfileName = "Weekend",
            });
            seed.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = now.AddDays(-3), Mgdl = 120 });
            await seed.SaveChangesAsync();
        }

        public DbContextOptions<NocturneDbContext> Options =>
            TestContexts.Options(AppConnectionString);

        private async Task GlucoseAtAsync(Guid tenant, double mgdl)
        {
            await using var context = new NocturneDbContext(Options) { TenantId = tenant };
            context.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = At, Mgdl = mgdl, TrendRate = 1, Noise = 1 });
            context.BGChecks.Add(new BGCheckEntity { Id = Guid.CreateVersion7(), Timestamp = At, Glucose = mgdl });
            context.MeterGlucose.Add(new MeterGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = At, Mgdl = mgdl });
            await context.SaveChangesAsync();
        }

        private async Task ReadingAtAsync(Guid tenant, double? trendRate, int? noise)
        {
            await using var db = new NocturneDbContext(Options) { TenantId = tenant };
            db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = At, Mgdl = 120, TrendRate = trendRate, Noise = noise });
            await db.SaveChangesAsync();
        }

        private async Task<Guid> TenantAsync()
        {
            var tenant = Guid.NewGuid();
            await using var conn = new NpgsqlConnection(MigratorConnectionString);
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"report-availability-{tenant:N}", "report-availability-test");
            return tenant;
        }
    }

    /// <summary>The tenant clock a test resolves, with the tenant's zone <paramref name="zone"/>.</summary>
    internal static TenantClockResolver Clock(TimeZoneInfo zone)
    {
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(zone.Id);
        return new TenantClockResolver(therapy.Object, new CategoryReadContext(), new ShareClockDouble(therapy.Object), NullLogger<TenantClockResolver>.Instance);
    }

    /// <summary>Each signal's state over the last week for <paramref name="tenant"/>, read as <paramref name="reader"/>.</summary>
    private async Task<IReadOnlyDictionary<string, string>> StatesAsync(
        Guid tenant, string[] scopes, ICategoryReadContext? reader = null, bool historyClamped = false)
    {
        await using var context = new NocturneDbContext(database.Options) { TenantId = tenant }.ReadingFrom(reader: reader);
        var result = await AvailabilityAsync(context, scopes, historyClamped);
        return result.Signals.ToDictionary(s => s.Signal, s => s.State);
    }

    private static Task<CustomReportSignalAvailability> AvailabilityAsync(NocturneDbContext context, string[] scopes, bool historyClamped)
    {
        var factory = context.AsFactory();
        var availability = new ReportSignalAvailability(
            ReportSpecValidatorTests.Registry, factory, Repositories(factory), TimeProvider.System, Clock(TimeZoneInfo.Utc), Mock.Of<Nocturne.Core.Contracts.Analytics.IDataOverviewService>());
        return availability.ForRangeAsync(168, new HashSet<string>(scopes), historyClamped, CancellationToken.None);
    }

    /// <summary>The source repositories over <paramref name="factory"/>, as the API registers them.</summary>
    internal static ReportSourceRepositories Repositories(INocturneDbContextFactory factory) => new(
        new NoHiddenSources(),
        new HeartRateRepository(factory, TimeProvider.System),
        new StepCountRepository(factory, TimeProvider.System),
        new FluidIntakeRepository(factory, TimeProvider.System),
        new BodyWeightRepository(factory, TimeProvider.System),
        new SleepSessionRepository(factory, time: TimeProvider.System),
        new DndWindowRepository(factory, time: TimeProvider.System),
        new TrackerRepository(factory, timeProvider: TimeProvider.System));

    private static CategoryReadContext Clamped()
    {
        var reader = new CategoryReadContext();
        reader.ClampMemberHistory();
        return reader;
    }

    [Fact]
    public async Task An_owner_finds_data_in_each_source_the_tenant_holds()
    {
        var states = await StatesAsync(database.Tenant, Everything);

        states["glucose"].Should().Be(ReportSignalAvailability.Data);
        states["iob"].Should().Be(ReportSignalAvailability.Data, "the loop's snapshots hold insulin on board");
        states["basalScheduled"].Should().Be(ReportSignalAvailability.Data, "a profile activation sets the scheduled basal");
        states["heartRate"].Should().Be(ReportSignalAvailability.None);
    }

    [Fact]
    public async Task A_scoped_credential_is_not_told_of_a_source_whose_scope_it_lacks()
    {
        var withoutDevices = await StatesAsync(database.Tenant, [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead]);
        var withoutTherapy = await StatesAsync(database.Tenant, [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead]);

        withoutDevices["iob"].Should().Be(ReportSignalAvailability.None, "the loop's snapshots need devices.read, so they are not asked");
        withoutDevices["pumpBattery"].Should().Be(ReportSignalAvailability.NoAccess);
        withoutTherapy["iob"].Should().Be(ReportSignalAvailability.Data);
        withoutTherapy["basal"].Should().Be(ReportSignalAvailability.None, "the profile activations need therapy.read, so they are not asked");
        withoutTherapy["profiles"].Should().Be(ReportSignalAvailability.NoAccess);
    }

    [Fact]
    public async Task A_clamped_member_learns_nothing_older_than_the_last_24_hours()
    {
        var states = await StatesAsync(database.Tenant, Everything, Clamped(), historyClamped: true);

        states["glucose"].Should().Be(ReportSignalAvailability.None, "the only reading is three days old");
        states["iob"].Should().Be(ReportSignalAvailability.Data, "the snapshot is two hours old");
    }

    [Fact]
    public async Task The_range_is_cut_to_the_last_24_hours_for_a_clamped_caller_as_a_run_cuts_it_whatever_the_database_shows()
    {
        var states = await StatesAsync(database.Tenant, Everything, reader: null, historyClamped: true);

        states["glucose"].Should().Be(ReportSignalAvailability.None);
        states["iob"].Should().Be(ReportSignalAvailability.Data);
    }

    [Fact]
    public async Task The_sources_of_their_own_modules_are_read_through_their_repositories()
    {
        var states = await StatesAsync(database.Modules, Everything);

        states["heartRate"].Should().Be(ReportSignalAvailability.Data);
        states["steps"].Should().Be(ReportSignalAvailability.Data);
        states["weight"].Should().Be(ReportSignalAvailability.Data);
        states["sleep"].Should().Be(ReportSignalAvailability.Data);
        states["sleepStages"].Should().Be(ReportSignalAvailability.Data);
        states["doNotDisturb"].Should().Be(ReportSignalAvailability.Data);
        states["glucose"].Should().Be(ReportSignalAvailability.None);
    }

    [Fact]
    public async Task A_clamped_caller_is_told_the_hours_read_not_the_hours_asked()
    {
        await using var context = new NocturneDbContext(database.Options) { TenantId = database.Tenant }.ReadingFrom(reader: Clamped());

        (await AvailabilityAsync(context, Everything, historyClamped: true)).Hours.Should().Be(24);
        (await AvailabilityAsync(context, Everything, historyClamped: false)).Hours.Should().Be(168);
    }

    [Fact]
    public async Task Another_tenant_sees_none_of_the_tenants_rows()
    {
        var states = await StatesAsync(database.Other, Everything);

        states["glucose"].Should().Be(ReportSignalAvailability.None);
        states["iob"].Should().Be(ReportSignalAvailability.None);
        states["basalScheduled"].Should().Be(ReportSignalAvailability.None);
    }

    public static TheoryData<string> SensorSources => ["sensorGlucose", "sensorTrendRates", "sensorNoise"];

    /// <summary>A sensor source has a reading in [from, to): one at the start counts, one at the end does not.</summary>
    [Theory]
    [MemberData(nameof(SensorSources))]
    public async Task A_sensor_source_counts_a_reading_at_the_start_of_the_range_and_not_at_its_end(string source)
    {
        var at = database.At;

        (await AnyInAsync(database.Edges, source, at, at.AddHours(1))).Should().BeTrue();
        (await AnyInAsync(database.Edges, source, at.AddHours(-1), at)).Should().BeFalse();
        (await AnyInAsync(database.Edges, source, at.AddHours(1), at.AddHours(2))).Should().BeFalse();
        (await AnyInAsync(database.Edges, source, at.AddHours(-2), at.AddHours(-1))).Should().BeFalse();
    }

    [Fact]
    public async Task The_trend_and_noise_sources_need_a_reading_that_holds_them()
    {
        var at = database.At;

        (await AnyInAsync(database.Bare, "sensorGlucose", at, at.AddHours(1))).Should().BeTrue();
        (await AnyInAsync(database.Bare, "sensorTrendRates", at, at.AddHours(1))).Should().BeFalse();
        (await AnyInAsync(database.Bare, "sensorNoise", at, at.AddHours(1))).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(SensorSources))]
    public async Task A_sensor_source_counts_a_reading_under_a_data_exclusion(string source)
    {
        var at = database.At;

        (await AnyInAsync(database.Excluded, source, at.AddHours(-1), at.AddHours(1))).Should().BeTrue();
    }

    private async Task<bool> AnyInAsync(Guid tenant, string source, DateTime from, DateTime to)
    {
        await using var context = new NocturneDbContext(database.Options) { TenantId = tenant }.ReadingFrom(reader: null);
        var read = source switch
        {
            "sensorGlucose" => ReportDataSources.SensorGlucose,
            "sensorTrendRates" => ReportDataSources.SensorTrendRates,
            _ => ReportDataSources.SensorNoise,
        };
        return await read.AnyInAsync(context, Repositories(context.AsFactory()), from, to, TimeZoneInfo.Utc, CancellationToken.None);
    }
}
