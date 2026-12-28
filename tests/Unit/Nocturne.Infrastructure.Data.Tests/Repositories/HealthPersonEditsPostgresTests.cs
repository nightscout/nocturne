using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>The rule of <see cref="PersonEdits"/> for the health series and for nights of sleep, on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class HealthPersonEditsPostgresTests(HealthPersonEditsPostgresTests.Database database)
    : IClassFixture<HealthPersonEditsPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("health_person_edits");

    private const string Key = "reading-1";
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IAuditContext Connector = new TestAuditActor { IsSystem = true };

    private readonly Guid _tenant = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"health-edits-{_tenant:N}", "health-edits-test");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static TestAuditActor Person() => new() { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.SessionCookie) };

    private static TestAuditActor App() =>
        new() { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.DirectGrant), TokenId = Guid.NewGuid() };

    private NocturneDbContext Context(IAuditContext? actor = null) => Context(actor, []);

    private NocturneDbContext Context(IAuditContext? actor, params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, _tenant, interceptors, _ => { }).ActingAs(actor);

    /// <summary>Lets the rival edit in once, before the first save.</summary>
    private sealed class BeforeTheSave(Func<Task> rival) : SaveChangesInterceptor
    {
        private Func<Task>? _rival = rival;

        public bool Interrupted => _rival is null;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _rival, null) is { } edit)
                await edit();
            return result;
        }
    }

    /// <summary>The connector's actor, which lets the rival edit in the first time a write asks who writes.</summary>
    private sealed class InterruptedConnector(Func<Task> rival) : IAuditContext
    {
        private Func<Task>? _rival = rival;

        public bool Interrupted => _rival is null;

        public bool IsSystem
        {
            get
            {
                if (Interlocked.Exchange(ref _rival, null) is { } edit)
                    Task.Run(edit).GetAwaiter().GetResult();
                return true;
            }
        }

        public Guid? SubjectId => null;
        public string? SubjectName => null;
        public string? AuthType => null;
        public string? IpAddress => null;
        public Guid? TokenId => null;
        public string? TraceId => null;
        public string? Endpoint => null;
    }

    /// <summary>One series: the value and the time of its one record, which is all a test changes.</summary>
    private abstract record Series
    {
        public abstract string ValueField { get; }

        public abstract Task SyncAsync(Func<IAuditContext, NocturneDbContext> open, IAuditContext actor, DateTime at, int value, string source);

        public abstract Task EditAsync(Func<IAuditContext, NocturneDbContext> open, IAuditContext actor, Guid id, DateTime at, int value);

        public abstract Task DeleteAsync(Func<IAuditContext, NocturneDbContext> open, IAuditContext actor, Guid id);

        public abstract Task<(Guid Id, DateTime At, int Value, string[]? Edited)> RowAsync(NocturneDbContext db);
    }

    private sealed record Series<TModel, TEntity>(
        string ValueField,
        Func<INocturneDbContextFactory, IHealthSeriesRepository<TModel>> Repository,
        Func<DateTime, int, string, TModel> Make,
        Func<TEntity, (DateTime At, int Value)> Read) : Series
        where TModel : class, IProcessableDocument
        where TEntity : class, IIdentified, IPersonEditedEntity
    {
        public override string ValueField { get; } = ValueField;

        private IHealthSeriesRepository<TModel> By(Func<IAuditContext, NocturneDbContext> open, IAuditContext actor) =>
            Repository(new SuppliedContextFactory(() => open(actor)));

        public override Task SyncAsync(
            Func<IAuditContext, NocturneDbContext> open, IAuditContext actor, DateTime at, int value, string source) =>
            By(open, actor).UpsertAsync([Make(at, value, source)]);

        public override async Task EditAsync(
            Func<IAuditContext, NocturneDbContext> open, IAuditContext actor, Guid id, DateTime at, int value) =>
            (await By(open, actor).UpdateAsync(id.ToString(), Make(at, value, "another-source"))).Should().NotBeNull();

        public override async Task DeleteAsync(Func<IAuditContext, NocturneDbContext> open, IAuditContext actor, Guid id) =>
            (await By(open, actor).DeleteAsync(id.ToString())).Should().BeTrue();

        public override async Task<(Guid Id, DateTime At, int Value, string[]? Edited)> RowAsync(NocturneDbContext db)
        {
            var row = await db.Set<TEntity>().AsNoTracking().SingleAsync();
            var (at, value) = Read(row);
            return (row.Id, at, value, row.EditedFields);
        }
    }

    private static readonly Dictionary<string, Series> AllSeries = new()
    {
        ["body weight"] = new Series<BodyWeight, BodyWeightEntity>(
            "WeightKg", contexts => new BodyWeightRepository(contexts, TimeProvider.System),
            (at, value, source) => new BodyWeight { Mills = at.ToMills(), WeightKg = value, DataSource = source, SyncIdentifier = Key },
            row => (row.Mills.ToUtcDateTime(), (int)row.WeightKg)),
        ["heart rate"] = new Series<HeartRate, HeartRateEntity>(
            "Bpm", contexts => new HeartRateRepository(contexts, TimeProvider.System),
            (at, value, source) => new HeartRate { Timestamp = at, Bpm = value, DataSource = source, SyncIdentifier = Key },
            row => (row.Timestamp, row.Bpm)),
        ["step count"] = new Series<StepCount, StepCountEntity>(
            "Metric", contexts => new StepCountRepository(contexts, TimeProvider.System),
            (at, value, source) => new StepCount { Timestamp = at, Metric = value, DataSource = source, SyncIdentifier = Key },
            row => (row.Timestamp, row.Metric)),
        ["fluid intake"] = new Series<FluidIntake, FluidIntakeEntity>(
            "VolumeMl", contexts => new FluidIntakeRepository(contexts, TimeProvider.System),
            (at, value, source) => new FluidIntake { Timestamp = at, VolumeMl = value, DataSource = source, SyncIdentifier = Key },
            row => (row.Timestamp, (int)row.VolumeMl)),
    };

    public static TheoryData<string> SeriesNames() => [.. AllSeries.Keys];

    private async Task<(Guid Id, DateTime At, int Value, string[]? Edited)> StoredAsync(
        Series series, string source = DataSources.GoogleHealthConnector)
    {
        await series.SyncAsync(Context, Connector, Noon, 80, source);
        return await RowAsync(series);
    }

    private async Task<(Guid Id, DateTime At, int Value, string[]? Edited)> RowAsync(Series series)
    {
        await using var db = Context();
        return await series.RowAsync(db);
    }

    private Task SyncAsync(Series series, IAuditContext? actor = null) =>
        series.SyncAsync(Context, actor ?? Connector, Noon.AddHours(1), 90, DataSources.GoogleHealthConnector);

    [Theory]
    [MemberData(nameof(SeriesNames))]
    public async Task A_sync_keeps_the_value_a_person_set_and_moves_the_time(string name)
    {
        var series = AllSeries[name];
        var stored = await StoredAsync(series);
        await series.EditAsync(Context, Person(), stored.Id, Noon, 70);

        await SyncAsync(series);
        await SyncAsync(series);

        var row = await RowAsync(series);
        (row.Id, row.At, row.Value).Should().Be((stored.Id, Noon.AddHours(1), 70));
        row.Edited.Should().Equal(series.ValueField);
    }

    [Theory]
    [MemberData(nameof(SeriesNames))]
    public async Task A_sync_keeps_the_time_a_person_set_and_takes_the_value(string name)
    {
        var series = AllSeries[name];
        var stored = await StoredAsync(series);
        await series.EditAsync(Context, Person(), stored.Id, Noon.AddMinutes(20), 80);

        await SyncAsync(series);

        var row = await RowAsync(series);
        (row.At, row.Value).Should().Be((Noon.AddMinutes(20), 90));
        row.Edited.Should().Equal("Timestamp");
    }

    [Theory]
    [MemberData(nameof(SeriesNames))]
    public async Task An_app_that_changes_a_field_makes_it_the_sources_again(string name)
    {
        var series = AllSeries[name];
        var stored = await StoredAsync(series);
        await series.EditAsync(Context, Person(), stored.Id, Noon.AddMinutes(20), 70);
        await series.EditAsync(Context, App(), stored.Id, Noon.AddMinutes(20), 60);
        (await RowAsync(series)).Edited.Should().Equal("Timestamp");

        await SyncAsync(series);

        var row = await RowAsync(series);
        (row.At, row.Value).Should().Be((Noon.AddMinutes(20), 90));
    }

    [Theory]
    [MemberData(nameof(SeriesNames))]
    public async Task An_edit_of_a_record_no_connector_reads_is_not_marked(string name)
    {
        var series = AllSeries[name];
        var stored = await StoredAsync(series, DataSources.XDrip);

        await series.EditAsync(Context, Person(), stored.Id, Noon, 70);

        var row = await RowAsync(series);
        (row.Value, row.Edited).Should().Be((70, null));
    }

    [Theory]
    [MemberData(nameof(SeriesNames))]
    public async Task A_sync_an_edit_overtakes_keeps_the_edit_and_writes_the_rest(string name)
    {
        var series = AllSeries[name];
        var stored = await StoredAsync(series);
        var connector = new InterruptedConnector(() => series.EditAsync(Context, Person(), stored.Id, Noon, 70));

        await SyncAsync(series, connector);

        connector.Interrupted.Should().BeTrue();
        var row = await RowAsync(series);
        (row.At, row.Value).Should().Be((Noon.AddHours(1), 70));
    }

    [Theory]
    [MemberData(nameof(SeriesNames))]
    public async Task A_delete_an_edit_overtakes_deletes_the_edited_record(string name)
    {
        var series = AllSeries[name];
        var stored = await StoredAsync(series);
        var rival = new BeforeTheSave(() => series.EditAsync(Context, Person(), stored.Id, Noon, 70));

        await series.DeleteAsync(actor => Context(actor, rival), Connector, stored.Id);

        rival.Interrupted.Should().BeTrue();
        await FluentActions.Awaiting(() => RowAsync(series)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_activity_the_connector_reads_again_keeps_the_edit_even_one_that_overtakes_it(bool overtakes)
    {
        var (heart, steps) = (AllSeries["heart rate"], AllSeries["step count"]);
        var (heartRow, stepRow) = (await StoredAsync(heart), await StoredAsync(steps));
        async Task EditAsync()
        {
            await heart.EditAsync(Context, Person(), heartRow.Id, Noon, 70);
            await steps.EditAsync(Context, Person(), stepRow.Id, Noon, 71);
        }
        var overtaken = new InterruptedConnector(EditAsync);
        if (!overtakes)
            await EditAsync();

        await new ActivityRecordRepository(
                new SuppliedContextFactory(() => Context(overtakes ? overtaken : Connector)), TimeProvider.System)
            .WriteHealthSeriesAsync(
                [(0, new HeartRate { Timestamp = Noon.AddHours(1), Bpm = 90, DataSource = DataSources.GoogleHealthConnector, SyncIdentifier = Key })],
                [(1, new StepCount { Timestamp = Noon.AddHours(1), Metric = 90, DataSource = DataSources.GoogleHealthConnector, SyncIdentifier = Key })]);

        overtaken.Interrupted.Should().Be(overtakes);
        var (heartAfter, stepsAfter) = (await RowAsync(heart), await RowAsync(steps));
        (heartAfter.At, heartAfter.Value, stepsAfter.At, stepsAfter.Value).Should().Be((Noon.AddHours(1), 70, Noon.AddHours(1), 71));
    }

    [Fact]
    public async Task An_edit_that_leaves_out_the_body_fat_leaves_it_to_the_source_and_one_that_sets_it_keeps_it()
    {
        BodyWeightRepository By(IAuditContext actor) => new(new SuppliedContextFactory(() => Context(actor)), TimeProvider.System);
        BodyWeight Weight(decimal kg, decimal? fat, decimal? lean) => new()
        {
            Mills = Noon.ToMills(),
            WeightKg = kg,
            BodyFatPercent = fat,
            LeanMassKg = lean,
            DataSource = DataSources.GoogleHealthConnector,
            SyncIdentifier = Key,
        };
        var id = (await By(Connector).UpsertAsync([Weight(80, 20, 60)])).Single().Id!;

        await By(Person()).UpdateAsync(id, Weight(80, null, 55));
        await By(Connector).UpsertAsync([Weight(81, 21, 61)]);

        var row = (await By(Connector).GetByIdAsync(id))!;
        (row.WeightKg, row.BodyFatPercent, row.LeanMassKg).Should().Be((81, 21, 55));
    }

    [Fact]
    public async Task A_reading_a_person_moved_does_not_move_the_point_a_sync_resumes_from()
    {
        HeartRateRepository By(IAuditContext actor) => new(new SuppliedContextFactory(() => Context(actor)), TimeProvider.System);
        HeartRate Beat(DateTime at, string key) => new() { Timestamp = at, Bpm = 80, DataSource = DataSources.NightscoutConnector, SyncIdentifier = key };
        Task<DateTime?> LatestAsync() => By(Connector).GetLatestTimestampAsync(DataSources.NightscoutConnector, Noon.AddDays(1));
        var stored = await By(Connector).UpsertAsync([Beat(Noon, "a"), Beat(Noon.AddMinutes(5), "b")]);

        await By(Person()).UpdateAsync(stored[1].Id!, Beat(Noon.AddHours(3), "b"));
        (await LatestAsync()).Should().Be(Noon);

        await By(Person()).UpdateAsync(stored[0].Id!, Beat(Noon.AddHours(2), "a"));
        (await LatestAsync()).Should().Be(Noon.AddHours(2), "a source with records is never read from its beginning");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reading_its_source_withdraws_stays_when_a_person_changed_it(bool edited)
    {
        var series = AllSeries["step count"];
        var stored = await StoredAsync(series, DataSources.GlookoConnector);
        if (edited)
            await series.EditAsync(Context, Person(), stored.Id, Noon, 70);

        var deleted = await new StepCountRepository(new SuppliedContextFactory(() => Context(Connector)), TimeProvider.System)
            .RetireAsync(DataSources.GlookoConnector, [stored.Id], deletedAt: null);

        deleted.Should().Be(edited ? 0 : 1);
    }

    [Fact]
    public async Task A_copy_of_a_reading_that_a_person_changed_is_not_deleted_with_its_original()
    {
        var series = AllSeries["heart rate"];
        var stored = await StoredAsync(series);
        var copies = new CopiedRowRepository(new SuppliedContextFactory(() => Context(Connector)));
        await series.EditAsync(Context, Person(), stored.Id, Noon, 70);

        (await copies.DeleteUneditedAsync(
            CopiedRowKind.HeartRate, DataSources.GoogleHealthConnector, [stored.Id.ToString()], auditedSince: null)).Should().BeEmpty();

        (await RowAsync(series)).Value.Should().Be(70);
    }

    private SleepSessionRepository Nights(IAuditContext actor) =>
        new(new SuppliedContextFactory(() => Context(actor)), TimeProvider.System);

    /// <summary>A night as the source gives it: <paramref name="version"/> 1 at first, 2 with another value in every field.</summary>
    private static SleepSession Night(int version, string? source = DataSources.GoogleHealthConnector)
    {
        var start = Noon.AddHours(10 + version);
        return new()
        {
            StartTime = start,
            EndTime = start.AddHours(8),
            DurationMs = 28_000_000 + version,
            Timezone = version == 1 ? "Europe/Paris" : "Europe/London",
            Type = version == 1 ? SleepSessionType.Overnight : SleepSessionType.Nap,
            DetectionMethod = version == 1 ? SleepDetectionMethod.AutoTentative : SleepDetectionMethod.AutoFinal,
            IsMainSleep = version == 1,
            TotalSleepMs = 20_000_000 + version,
            TotalAwakeMs = 1_000_000 + version,
            DeepSleepMs = 5_000_000 + version,
            LightSleepMs = 6_000_000 + version,
            RemSleepMs = 7_000_000 + version,
            SleepLatencyMs = 100_000 + version,
            Efficiency = 80 + version,
            RestlessPeriods = version,
            SleepScore = (short)(80 + version),
            AvgHeartRate = 50 + version,
            MinHeartRate = 40 + version,
            AvgHrv = 30 + version,
            AvgBreathRate = 10 + version,
            AvgSpo2 = 95 + version,
            Source = SleepSource.Google,
            SourceApp = "Google Health",
            OriginalId = "night-1",
            DataSource = source,
            Metadata = new() { ["notes"] = $"note {version}", ["name"] = $"name {version}" },
            Stages = [new() { StartTime = start, EndTime = start.AddHours(version), Stage = SleepStageType.Deep, Ordinal = 0 }],
            BiometricSamples = [new() { Timestamp = start, HeartRate = 50 + version }],
        };
    }

    private async Task<SleepSession> StoredNightAsync(string? source = DataSources.GoogleHealthConnector)
    {
        var id = (await Nights(Connector).UpsertSessionAsync(Night(1, source))).Id!;
        return await NightAsync(id);
    }

    private async Task<SleepSession> NightAsync(string id) => (await Nights(Connector).GetSessionByIdAsync(Guid.Parse(id)))!;

    private async Task<string[]?> MarksOfTheNightAsync()
    {
        await using var db = Context();
        return (await db.SleepSessions.AsNoTracking().SingleAsync()).EditedFields;
    }

    public static readonly TheoryData<string, string> NightEdits = new()
    {
        { "start", "Timestamp" },
        { "end", "Timestamp" },
        { "length", "Timestamp" },
        { "timezone", "Timezone" },
        { "type", "Type" },
        { "main sleep", "IsMainSleep" },
        { "time asleep", "TotalSleepMs" },
        { "deep sleep", "TotalSleepMs" },
        { "restless periods", "TotalSleepMs" },
        { "score", "SleepScore" },
        { "average heart rate", "AvgHeartRate" },
        { "lowest heart rate", "MinHeartRate" },
        { "heart rate variability", "AvgHrv" },
        { "breath rate", "AvgBreathRate" },
        { "oxygen", "AvgSpo2" },
        { "stages", "Stages" },
        { "samples", "BiometricSamples" },
        { "notes", "Metadata/notes" },
    };

    private static void Edit(SleepSession night, string what)
    {
        switch (what)
        {
            case "start": night.StartTime = night.StartTime.AddMinutes(20); break;
            case "end": night.EndTime = night.EndTime.AddMinutes(20); break;
            case "length": night.DurationMs = 12_345; break;
            case "timezone": night.Timezone = "Asia/Tokyo"; break;
            case "type": night.Type = SleepSessionType.Rest; break;
            case "main sleep": night.IsMainSleep = !night.IsMainSleep; break;
            case "time asleep": night.TotalSleepMs = 12_345; break;
            case "deep sleep": night.DeepSleepMs = 12_345; break;
            case "restless periods": night.RestlessPeriods = 99; break;
            case "score": night.SleepScore = 12; break;
            case "average heart rate": night.AvgHeartRate = 99; break;
            case "lowest heart rate": night.MinHeartRate = 99; break;
            case "heart rate variability": night.AvgHrv = 99; break;
            case "breath rate": night.AvgBreathRate = 99; break;
            case "oxygen": night.AvgSpo2 = 12; break;
            case "stages": night.Stages![0].Stage = SleepStageType.Rem; break;
            case "samples": night.BiometricSamples![0].HeartRate = 99; break;
            case "notes": night.Metadata!["notes"] = "slept badly"; break;
            default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
    }

    /// <summary>What a night holds in each field a person can change, under the name its mark has.</summary>
    private static Dictionary<string, string> FieldsOf(SleepSession night) => new()
    {
        ["Timestamp"] = $"{night.StartTime:O} {night.EndTime:O} {night.DurationMs}",
        ["Timezone"] = $"{night.Timezone}",
        ["Type"] = $"{night.Type}",
        ["IsMainSleep"] = $"{night.IsMainSleep}",
        ["TotalSleepMs"] =
            $"{night.TotalSleepMs} {night.TotalAwakeMs} {night.DeepSleepMs} {night.LightSleepMs} {night.RemSleepMs} {night.SleepLatencyMs} "
            + $"{night.Efficiency} {night.RestlessPeriods}",
        ["SleepScore"] = $"{night.SleepScore}",
        ["AvgHeartRate"] = $"{night.AvgHeartRate}",
        ["MinHeartRate"] = $"{night.MinHeartRate}",
        ["AvgHrv"] = $"{night.AvgHrv}",
        ["AvgBreathRate"] = $"{night.AvgBreathRate}",
        ["AvgSpo2"] = $"{night.AvgSpo2}",
        ["Stages"] = string.Join(' ', night.Stages!.Select(s => $"{s.StartTime:O} {s.EndTime:O} {s.Stage}")),
        ["BiometricSamples"] = string.Join(' ', night.BiometricSamples!.Select(s => $"{s.Timestamp:O} {s.HeartRate}")),
        ["Metadata/notes"] = $"{night.Metadata?.GetValueOrDefault("notes")}",
        ["Metadata/name"] = $"{night.Metadata?.GetValueOrDefault("name")}",
        ["DetectionMethod"] = $"{night.DetectionMethod}",
    };

    [Theory]
    [MemberData(nameof(NightEdits))]
    public async Task A_sync_keeps_what_a_person_changed_of_a_night_and_every_other_field_follows_the_source(string what, string field)
    {
        var night = await StoredNightAsync();
        Edit(night, what);
        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);
        (await MarksOfTheNightAsync()).Should().Equal(field);

        await Nights(Connector).UpsertSessionAsync(Night(2));
        await Nights(Connector).UpsertSessionAsync(Night(2));

        var expected = FieldsOf(Night(2));
        expected[field] = FieldsOf(night)[field];
        FieldsOf(await NightAsync(night.Id!)).Should().BeEquivalentTo(expected);
        (await MarksOfTheNightAsync()).Should().Equal(field);
    }

    [Theory]
    [InlineData(SleepSource.Google)]
    [InlineData(SleepSource.Oura)]
    public async Task A_night_an_import_stored_with_no_data_source_keeps_the_edit_too(SleepSource platform)
    {
        SleepSession Sent(int version)
        {
            var sent = Night(version, source: null);
            sent.Source = platform;
            return sent;
        }
        var night = await NightAsync((await Nights(Connector).UpsertSessionAsync(Sent(1))).Id!);
        Edit(night, "score");
        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);

        await Nights(Connector).UpsertSessionAsync(Sent(2));

        (await NightAsync(night.Id!)).SleepScore.Should().Be(12);
    }

    [Fact]
    public async Task An_edit_of_a_night_that_an_app_sent_is_not_marked()
    {
        var night = await StoredNightAsync(DataSources.XDrip);
        Edit(night, "score");

        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);

        (await MarksOfTheNightAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_person_who_sends_the_night_again_marks_what_they_changed()
    {
        var night = await StoredNightAsync();
        Edit(night, "score");

        await Nights(Person()).UpsertSessionAsync(night);

        (await MarksOfTheNightAsync()).Should().Equal("SleepScore");
    }

    [Fact]
    public async Task An_app_that_changes_a_night_makes_what_it_changed_the_sources_again()
    {
        var night = await StoredNightAsync();
        foreach (var what in new[] { "stages", "samples", "score" })
            Edit(night, what);
        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);
        night.SleepScore = 13;
        night.Stages![0].Stage = SleepStageType.Light;

        await Nights(App()).UpdateSessionAsync(Guid.Parse(night.Id!), night);

        (await MarksOfTheNightAsync()).Should().Equal("BiometricSamples");
        FieldsOf(await NightAsync(night.Id!)).Should().BeEquivalentTo(FieldsOf(night));
    }

    [Fact]
    public async Task A_later_edit_without_the_stages_keeps_the_ones_the_person_set_and_marks_no_others()
    {
        var night = await StoredNightAsync();
        Edit(night, "stages");
        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);
        var again = Night(1);
        Edit(again, "score");
        (again.Stages, again.BiometricSamples) = (null, null);

        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), again);

        (await MarksOfTheNightAsync()).Should().Equal("SleepScore", "Stages");
        var stored = await NightAsync(night.Id!);
        FieldsOf(stored)["Stages"].Should().Be(FieldsOf(night)["Stages"]);
        stored.BiometricSamples.Should().BeEmpty();
        await Nights(Connector).UpsertSessionAsync(Night(2));
        (await NightAsync(night.Id!)).BiometricSamples.Should().ContainSingle();
    }

    /// <summary>No source sends the person's own night again, so an edit that takes a value away has to take it away.</summary>
    [Fact]
    public async Task A_person_can_clear_a_value_of_their_own_night()
    {
        var own = Night(1, source: null);
        (own.Source, own.SourceApp, own.OriginalId) = (SleepSource.Manual, null, null);
        var night = await NightAsync((await Nights(Person()).UpsertSessionAsync(own)).Id!);
        Edit(night, "score");
        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);
        (await MarksOfTheNightAsync()).Should().BeNull();
        night.SleepScore = null;

        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);

        (await NightAsync(night.Id!)).SleepScore.Should().BeNull();
    }

    /// <summary>The first edit is of the notes alone and the second of the length, before the source sends the night again.</summary>
    [Theory]
    [InlineData(SleepSessionType.Rest, true)]
    [InlineData(SleepSessionType.Rest, false)]
    [InlineData(SleepSessionType.Nap, false)]
    public async Task Edits_as_an_activity_leave_what_an_activity_cannot_say_as_it_was(SleepSessionType kind, bool saysTheKind)
    {
        var rest = Night(1);
        rest.Type = kind;
        var night = await NightAsync((await Nights(Connector).UpsertSessionAsync(rest)).Id!);
        async Task EditAsync(Action<Activity> edit)
        {
            var activity = ActivityStateSpanMapper.SleepSessionToActivity(await NightAsync(night.Id!));
            edit(activity);
            if (!saysTheKind)
                activity.Type = null;
            await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), ActivityStateSpanMapper.ToSleepSession(activity));
        }

        await EditAsync(activity => activity.Notes = "slept badly");
        await EditAsync(activity => activity.Duration = 300);

        (await MarksOfTheNightAsync()).Should().Equal("Metadata/notes", "Timestamp");
        var (before, after) = (FieldsOf(night), FieldsOf(await NightAsync(night.Id!)));
        foreach (var field in before.Keys.Except(["Metadata/notes", "Timestamp"]))
            after[field].Should().Be(before[field], field);
    }

    /// <summary>The night has the shape of an activity, but the edit is of the night itself.</summary>
    [Fact]
    public async Task An_edit_of_a_night_that_came_as_an_activity_stores_all_that_it_says()
    {
        var stored = ActivityStateSpanMapper.ToSleepSession(new Activity { Type = "sleep", Mills = Noon.ToMills(), Duration = 480 });
        (stored.OriginalId, stored.DataSource) = ("night-1", DataSources.NightscoutConnector);
        var night = await NightAsync((await Nights(Connector).UpsertSessionAsync(stored)).Id!);
        (night.SleepScore, night.Type, night.Timezone) = (80, SleepSessionType.Rest, "Asia/Tokyo");
        night.BiometricSamples = [new() { Timestamp = Noon, HeartRate = 51 }];

        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);

        FieldsOf(await NightAsync(night.Id!)).Should().BeEquivalentTo(FieldsOf(night));
        (await MarksOfTheNightAsync()).Should().Equal("BiometricSamples", "SleepScore", "Timezone", "Type");
    }

    [Fact]
    public async Task A_night_that_came_as_an_activity_takes_the_time_asleep_with_the_length()
    {
        var stored = ActivityStateSpanMapper.ToSleepSession(new Activity { Type = "sleep", Mills = Noon.ToMills(), Duration = 480 });
        (stored.OriginalId, stored.DataSource) = ("night-1", DataSources.NightscoutConnector);
        var night = await NightAsync((await Nights(Connector).UpsertSessionAsync(stored)).Id!);
        var activity = ActivityStateSpanMapper.SleepSessionToActivity(night);
        activity.Duration = 300;

        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), ActivityStateSpanMapper.ToSleepSession(activity));

        (await NightAsync(night.Id!)).TotalSleepMs.Should().Be(5 * 3_600_000);
    }

    public static TheoryData<string, bool, bool, double?, int> NightsWithoutALength()
    {
        var data = new TheoryData<string, bool, bool, double?, int>();
        foreach (var (writer, copy) in new[] { ("person", false), ("app", false), ("app", true), ("connector", true) })
            foreach (var cameAsActivity in new[] { false, true })
                foreach (var (duration, laterBy) in new (double?, int)[] { (null, 0), (null, 25), (0, 0) })
                    data.Add(writer, copy, cameAsActivity, duration, laterBy);
        return data;
    }

    public static readonly TheoryData<string, bool> ActivityWriters = new()
    {
        { "person", false }, { "person", true }, { "app", false }, { "app", true }, { "connector", true },
    };

    /// <summary>An app edits the night, or sends a copy of it that names its id, as write-back's copy in Nightscout does.</summary>
    [Theory]
    [MemberData(nameof(ActivityWriters))]
    public async Task A_night_sent_as_an_activity_keeps_what_an_activity_cannot_say_whoever_sends_it(string writer, bool copy)
    {
        IAuditContext actor = writer switch { "person" => Person(), "app" => App(), _ => Connector };
        var sent = Night(1);
        sent.SourceDevice = "ring";
        sent.Metadata!["googleSleepType"] = "STAGES";
        var night = await NightAsync((await Nights(Connector).UpsertSessionAsync(sent)).Id!);
        var activity = ActivityStateSpanMapper.SleepSessionToActivity(night);
        activity.Notes = "slept badly";
        var edit = ActivityStateSpanMapper.ToSleepSession(activity);

        if (copy)
        {
            edit.Id = night.Id;
            await Nights(actor).UpsertSessionAsync(edit);
        }
        else
        {
            await Nights(actor).UpdateSessionAsync(Guid.Parse(night.Id!), edit);
        }

        var stored = await NightAsync(night.Id!);
        var expected = FieldsOf(night);
        expected["Metadata/notes"] = "slept badly";
        FieldsOf(stored).Should().BeEquivalentTo(expected);
        (stored.Source, stored.SourceApp, stored.SourceDevice, stored.OriginalId, stored.DataSource)
            .Should().Be((night.Source, night.SourceApp, "ring", night.OriginalId, night.DataSource));
        $"{stored.Metadata!["googleSleepType"]}".Should().Be("STAGES");
    }

    [Theory]
    [MemberData(nameof(NightsWithoutALength))]
    public async Task A_night_sent_as_an_activity_without_a_length_keeps_its_own(
        string writer, bool copy, bool cameAsActivity, double? duration, int laterBy)
    {
        IAuditContext actor = writer switch { "person" => Person(), "app" => App(), _ => Connector };
        var sent = cameAsActivity
            ? ActivityStateSpanMapper.ToSleepSession(new Activity { Type = "sleep", Mills = Noon.ToMills(), Duration = 390 })
            : Night(1);
        (sent.OriginalId, sent.DataSource) = ("night-1", DataSources.NightscoutConnector);
        sent.EndTime = sent.StartTime.AddMinutes(390);
        var night = await NightAsync((await Nights(Connector).UpsertSessionAsync(sent)).Id!);
        var activity = ActivityStateSpanMapper.SleepSessionToActivity(night);
        (activity.Notes, activity.Duration, activity.Mills) = ("slept badly", duration, night.StartMills + laterBy * 60_000);
        var edit = ActivityStateSpanMapper.ToSleepSession(activity);
        edit.Id = night.Id;

        if (copy)
            await Nights(actor).UpsertSessionAsync(edit);
        else
            await Nights(actor).UpdateSessionAsync(Guid.Parse(night.Id!), edit);

        var stored = await NightAsync(night.Id!);
        (stored.StartTime, stored.EndTime, stored.DurationMs, stored.TotalSleepMs).Should().Be(
            (night.StartTime.AddMinutes(laterBy), night.EndTime.AddMinutes(laterBy), night.DurationMs, night.TotalSleepMs));
        string[] marks = laterBy == 0 ? ["Metadata/notes"] : ["Metadata/notes", "Timestamp"];
        (await MarksOfTheNightAsync()).Should().BeEquivalentTo(writer == "person" ? marks : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_length_a_person_gave_a_night_stays_theirs_when_an_app_sends_it_without_one(bool deleted)
    {
        var night = await StoredNightAsync();
        night.EndTime = night.StartTime.AddMinutes(300);
        night.DurationMs = 300 * 60_000;
        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);
        if (deleted)
        {
            // A delete whose re-import was allowed leaves a row that no longer blocks its night.
            await using var db = Context(Connector);
            await db.SleepSessions.ExecuteUpdateAsync(set => set.SetProperty(s => s.DeletedAt, Noon));
        }
        var copy = ActivityStateSpanMapper.ToSleepSession(new Activity { Type = "sleep", Mills = night.StartMills });
        copy.Id = night.Id;

        await Nights(App()).UpsertSessionAsync(copy);

        var stored = await NightAsync(night.Id!);
        (stored.EndTime, stored.DurationMs).Should().Be((night.EndTime, night.DurationMs));
        (await MarksOfTheNightAsync()).Should().Equal("Timestamp");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_night_its_source_withdrew_and_a_client_sends_as_an_activity_holds_only_what_was_sent(bool person)
    {
        var sent = Night(1);
        sent.EndTime = sent.StartTime.AddHours(6);
        var night = await NightAsync((await Nights(Connector).UpsertSessionAsync(sent)).Id!);
        (await Nights(Connector).RetireAsync(night.Source, night.SourceApp!, [Guid.Parse(night.Id!)], Noon)).Should().Be(1);
        var activity = ActivityStateSpanMapper.SleepSessionToActivity(night);
        activity.Duration = null;
        var copy = ActivityStateSpanMapper.ToSleepSession(activity);
        copy.Id = night.Id;

        await Nights(person ? Person() : App()).UpsertSessionAsync(copy);

        var stored = await NightAsync(night.Id!);
        (stored.SleepScore, stored.DeepSleepMs, stored.Timezone, stored.SourceApp).Should().Be((null, null, null, null));
        (stored.Stages!.Count, stored.BiometricSamples!.Count).Should().Be((0, 0));
        stored.EndTime.Should().Be(stored.StartTime.AddHours(8), "the length its source gave went with it");
    }

    [Fact]
    public async Task An_app_that_edits_a_night_as_an_activity_changes_what_an_activity_says()
    {
        var night = await StoredNightAsync();

        await Nights(App()).UpdateSessionAsync(Guid.Parse(night.Id!), ActivityStateSpanMapper.ToSleepSession(
            new Activity { Type = "nap", Mills = night.StartMills + 60_000, Duration = 90 }));

        var stored = await NightAsync(night.Id!);
        (stored.StartTime, stored.EndTime, stored.DurationMs, stored.Type).Should().Be(
            (night.StartTime.AddMinutes(1), night.StartTime.AddMinutes(91), 90 * 60_000, SleepSessionType.Nap));
        (stored.Metadata!.ContainsKey("notes"), stored.Metadata.ContainsKey("name")).Should().Be((false, false));
        FieldsOf(stored)["Stages"].Should().Be(FieldsOf(night)["Stages"]);
    }

    /// <summary>What an activity cannot say is not a change of it, so it stays the person's.</summary>
    [Fact]
    public async Task An_app_that_edits_a_night_as_an_activity_leaves_a_persons_score_theirs()
    {
        var night = await StoredNightAsync();
        Edit(night, "score");
        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), night);
        var activity = ActivityStateSpanMapper.SleepSessionToActivity(night);
        activity.Notes = "slept badly";

        await Nights(App()).UpdateSessionAsync(Guid.Parse(night.Id!), ActivityStateSpanMapper.ToSleepSession(activity));

        (await MarksOfTheNightAsync()).Should().Equal("SleepScore");
        (await NightAsync(night.Id!)).SleepScore.Should().Be(night.SleepScore);
    }

    /// <summary>A Nightscout activity knows the times, the kind and the notes of a night, and no more.</summary>
    [Fact]
    public async Task A_night_edited_as_an_activity_marks_only_what_the_person_changed()
    {
        var night = await StoredNightAsync();
        var activity = ActivityStateSpanMapper.SleepSessionToActivity(night);
        activity.Notes = "slept badly";

        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), ActivityStateSpanMapper.ToSleepSession(activity));
        (await MarksOfTheNightAsync()).Should().Equal("Metadata/notes");
        await Nights(Connector).UpsertSessionAsync(Night(2));

        var expected = FieldsOf(Night(2));
        expected["Metadata/notes"] = "slept badly";
        FieldsOf(await NightAsync(night.Id!)).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task A_night_a_person_gave_other_times_as_an_activity_keeps_them_with_the_length()
    {
        var night = await StoredNightAsync();
        var activity = ActivityStateSpanMapper.SleepSessionToActivity(night);
        activity.Duration = 300;

        await Nights(Person()).UpdateSessionAsync(Guid.Parse(night.Id!), ActivityStateSpanMapper.ToSleepSession(activity));
        await Nights(Connector).UpsertSessionAsync(Night(2));

        var row = await NightAsync(night.Id!);
        (row.StartTime, row.EndTime, row.DurationMs).Should().Be((night.StartTime, night.StartTime.AddHours(5), 5 * 3_600_000));
        row.TotalSleepMs.Should().Be(Night(2).TotalSleepMs);
        (await MarksOfTheNightAsync()).Should().Equal("Timestamp");
    }
}
