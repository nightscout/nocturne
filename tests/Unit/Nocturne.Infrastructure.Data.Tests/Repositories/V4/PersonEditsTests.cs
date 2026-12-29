using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using BolusType = Nocturne.Core.Models.V4.BolusType;
using CalculationType = Nocturne.Core.Models.V4.CalculationType;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// The rule of <see cref="PersonEdits"/>, through every way a repository writes onto a stored row.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class PersonEditsTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;
    private const string LegacyId = "glooko_1";
    private const string SyncId = "glooko-sync-1";

    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Humalog = Guid.NewGuid();
    private static readonly Guid Fiasp = Guid.NewGuid();
    private static readonly Guid PumpA = Guid.NewGuid();
    private static readonly Guid PumpB = Guid.NewGuid();

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "tenant-c");
    private readonly NocturneDbContext _context;
    private readonly TestAuditActor _actor = new();
    private readonly List<RecordsChanged> _published = [];
    private readonly BolusRepository _boluses;
    private readonly CarbIntakeRepository _carbIntakes;
    private readonly BGCheckRepository _bgChecks;
    private readonly DeviceEventRepository _deviceEvents;
    private readonly NoteRepository _notes;
    private readonly TempBasalRepository _tempBasals;
    private readonly BasalInjectionRepository _injections;
    private readonly SensorGlucoseRepository _readings;
    private readonly MeterGlucoseRepository _meterReadings;
    private readonly CalibrationRepository _calibrations;
    private readonly BolusCalculationRepository _calculations;

    public PersonEditsTests()
    {
        _context = _db.CreateContext();
        _context.PatientDevices.AddRange(new[] { PumpA, PumpB }.Select(id => new PatientDeviceEntity { Id = id, TenantId = Tenant }));
        _context.SaveChanges();
        var contexts = new TestNocturneDbContextFactory(_context);
        var linker = Mock.Of<IDuplicateLinker>();
        var changes = new Mock<IRecordChangePublisher>();
        changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback<RecordsChanged, CancellationToken>((batch, _) => _published.Add(batch))
            .Returns(Task.CompletedTask);
        _boluses = new BolusRepository(contexts, linker, _actor, NullLogger<BolusRepository>.Instance, changes.Object);
        _carbIntakes = new CarbIntakeRepository(contexts, linker, _actor, NullLogger<CarbIntakeRepository>.Instance, changes.Object);
        _notes = new NoteRepository(contexts, linker, _actor, NullLogger<NoteRepository>.Instance, changes.Object);
        _tempBasals = new TempBasalRepository(contexts, linker, _actor, NullLogger<TempBasalRepository>.Instance, changes.Object);
        _injections = new BasalInjectionRepository(contexts, _actor, NullLogger<BasalInjectionRepository>.Instance, changes.Object);
        _readings = new SensorGlucoseRepository(contexts, linker, _actor, NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System, changes.Object);
        _meterReadings = new MeterGlucoseRepository(contexts, _actor, NullLogger<MeterGlucoseRepository>.Instance, changes.Object);
        _calibrations = new CalibrationRepository(contexts, _actor, NullLogger<CalibrationRepository>.Instance, changes.Object);
        _calculations = new BolusCalculationRepository(contexts, linker, _actor, NullLogger<BolusCalculationRepository>.Instance, changes.Object);
        _bgChecks = new BGCheckRepository(contexts, linker, _actor, NullLogger<BGCheckRepository>.Instance, changes.Object);
        _deviceEvents = new DeviceEventRepository(contexts, linker, _actor, NullLogger<DeviceEventRepository>.Instance, changes.Object);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private void ActAs(AuthType authType, Guid? grant = null)
    {
        (_actor.IsSystem, _actor.SubjectId, _actor.AuthType, _actor.TokenId) = (false, Guid.NewGuid(), authType.ToString(), grant);
    }

    private void ActAsAPerson() => ActAs(AuthType.SessionCookie, Guid.NewGuid());

    private void ActAsTheConnector() =>
        (_actor.IsSystem, _actor.SubjectId, _actor.AuthType, _actor.TokenId) = (true, null, null, null);

    public enum Path
    {
        SyncBatch,
        SyncOne,
        ByLegacyId,
        ById,
    }

    private async Task WriteAsync<TModel, TEntity>(
        V4RepositoryBase<TModel, TEntity> repository, Path path, TModel record)
        where TModel : class, IV4Record
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped
    {
        _context.ChangeTracker.Clear();
        switch (path)
        {
            case Path.SyncBatch: await repository.BulkCreateAsync([record], WriteOrigin.Live); break;
            case Path.SyncOne: await repository.CreateAsync(record, WriteOrigin.Live); break;
            case Path.ByLegacyId: await repository.BulkUpsertAsync([record], WriteOrigin.Live); break;
            default:
                var id = await _context.Set<TEntity>().AsNoTracking().Select(e => e.Id).SingleAsync();
                await repository.UpdateAsync(id, record, WriteOrigin.Live);
                break;
        }

        _context.ChangeTracker.Clear();
    }

    private async Task<TModel> StoredAsync<TModel, TEntity>(V4RepositoryBase<TModel, TEntity> repository)
        where TModel : class, IV4Record
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped
    {
        _context.ChangeTracker.Clear();
        return (await repository.GetByIdAsync(await _context.Set<TEntity>().AsNoTracking().Select(e => e.Id).SingleAsync()))!;
    }

    private static Bolus Bolus() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "pump",
        Insulin = 4,
        Programmed = 5,
        Delivered = 4,
        BolusType = BolusType.Normal,
        Duration = 10,
        Unabsorbed = 1,
        InsulinType = "Humalog",
        InsulinContext = Insulin(Humalog, 4),
        PatientDeviceId = PumpA,
    };

    private static CarbIntake Carbs() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "pump",
        Carbs = 40,
        CarbTime = 5,
        AbsorptionTime = 180,
        FatGrams = 10,
        ProteinGrams = 12,
    };

    private static BGCheck Check() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "meter",
        Glucose = 120,
        Units = GlucoseUnit.MgDl,
        GlucoseType = GlucoseType.Finger,
    };

    private static DeviceEvent Change() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "pump",
        EventType = DeviceEventType.SiteChange,
        Notes = "left",
        PatientDeviceId = PumpA,
    };

    private static Note Remark() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "pump",
        Text = "ran",
        EventType = "Note",
    };

    private static TempBasal Basal() => new()
    {
        StartTimestamp = Noon,
        EndTimestamp = Noon.AddHours(1),
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "pump",
        Rate = 0.85,
        ScheduledRate = 0.85,
        Origin = TempBasalOrigin.Scheduled,
        PatientDeviceId = PumpA,
    };

    private static BasalInjection Injection() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "pen",
        Units = 20,
        Notes = "left",
        InsulinContext = Insulin(Humalog, 4),
        PatientDeviceId = PumpA,
    };

    private static SensorGlucose Reading() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        SyncIdentifier = SyncId,
        LegacyId = LegacyId,
        Device = "sensor",
        Mgdl = 39,
        OutsideSensorRange = SensorRangeSide.Below,
        Direction = GlucoseDirection.Flat,
        TrendRate = 0,
        Noise = 1,
        Filtered = 100,
        Unfiltered = 101,
        Delta = 1,
        Quality = SensorGlucoseQuality.Uncertain,
        PatientDeviceId = PumpA,
    };

    private static MeterGlucose MeterReading() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        LegacyId = LegacyId,
        Device = "meter",
        Mgdl = 120,
        PatientDeviceId = PumpA,
    };

    private static Calibration Formula() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        LegacyId = LegacyId,
        Device = "sensor",
        Slope = 800,
        Intercept = 30000,
        Scale = 1,
    };

    private static BolusCalculation Calculation() => new()
    {
        Timestamp = Noon,
        UtcOffset = 60,
        DataSource = Source,
        LegacyId = LegacyId,
        Device = "pump",
        BloodGlucoseInput = 180,
        BloodGlucoseInputSource = "Finger",
        CarbInput = 40,
        InsulinOnBoard = 1,
        InsulinRecommendation = 5,
        InsulinRecommendationForCorrection = 1,
        InsulinRecommendationForCarbs = 4,
        CarbRatio = 10,
        CalculationType = CalculationType.Suggested,
        InsulinProgrammed = 5,
        EnteredInsulin = 4,
        SplitNow = 60,
        SplitExt = 40,
        PreBolus = 15,
    };

    private static TreatmentInsulinContext Insulin(Guid id, double dia) =>
        new() { PatientInsulinId = id, InsulinName = "x", Dia = dia, Peak = 75 };

    /// <summary>
    /// A field a person can change: the edit, the source's later correction of the same field, and the value.
    /// </summary>
    private sealed record Case<T>(string Field, Action<T> Edit, Action<T> Correct, Func<T, object?> Read);

    private static readonly Case<Bolus>[] BolusCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Insulin", r => r.Insulin = 3, r => r.Insulin = 4.5, r => r.Insulin),
        new("Programmed", r => r.Programmed = 6, r => r.Programmed = 7, r => r.Programmed),
        new("Programmed", r => r.Programmed = null, r => r.Programmed = 7, r => r.Programmed),
        new("Delivered", r => r.Delivered = 3, r => r.Delivered = 2, r => r.Delivered),
        new("BolusType", r => r.BolusType = BolusType.Square, r => r.BolusType = BolusType.Dual, r => r.BolusType),
        new("Kind", r => r.Automatic = true, _ => { }, r => (r.Automatic, r.Kind)),
        new("Duration", r => r.Duration = 20, r => r.Duration = 30, r => r.Duration),
        new("Duration", r => r.Duration = null, r => r.Duration = 30, r => r.Duration),
        new("ImmediateInsulin", r => r.ImmediateInsulin = 1, r => r.ImmediateInsulin = 2, r => r.ImmediateInsulin),
        new("InsulinType", r => (r.InsulinType, r.InsulinContext) = ("Fiasp", Insulin(Fiasp, 3)),
            r => (r.InsulinType, r.InsulinContext) = ("Novolog", Insulin(Humalog, 5)), r => (r.InsulinType, r.InsulinContext)),
        new("InsulinType", r => (r.InsulinType, r.InsulinContext) = ("Fiasp", null),
            r => (r.InsulinType, r.InsulinContext) = ("Novolog", Insulin(Humalog, 5)), r => (r.InsulinType, r.InsulinContext)),
        new("Unabsorbed", r => r.Unabsorbed = 2, r => r.Unabsorbed = 3, r => r.Unabsorbed),
    ];

    private static readonly Case<CarbIntake>[] CarbCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Carbs", r => r.Carbs = 30, r => r.Carbs = 50, r => r.Carbs),
        new("CarbTime", r => r.CarbTime = 10, r => r.CarbTime = 15, r => r.CarbTime),
        new("CarbTime", r => r.CarbTime = null, r => r.CarbTime = 15, r => r.CarbTime),
        new("AbsorptionTime", r => r.AbsorptionTime = 240, r => r.AbsorptionTime = 120, r => r.AbsorptionTime),
        new("FatGrams", r => r.FatGrams = 20, r => r.FatGrams = 30, r => r.FatGrams),
        new("ProteinGrams", r => r.ProteinGrams = 20, r => r.ProteinGrams = 30, r => r.ProteinGrams),
    ];

    private static readonly Case<BGCheck>[] CheckCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Glucose", r => r.Glucose = 100, r => (r.Glucose, r.Units) = (7, GlucoseUnit.Mmol), r => (r.Glucose, r.Units)),
        new("Glucose", r => (r.Glucose, r.Units) = (6, GlucoseUnit.Mmol), r => r.Glucose = 130, r => (r.Glucose, r.Units)),
        new("GlucoseType", r => r.GlucoseType = GlucoseType.Sensor, _ => { }, r => r.GlucoseType),
    ];

    private static readonly Case<DeviceEvent>[] ChangeCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("EventType", r => r.EventType = DeviceEventType.SensorChange, r => r.EventType = DeviceEventType.InsulinChange, r => r.EventType),
        new("Notes", r => r.Notes = "right", r => r.Notes = "abdomen", r => r.Notes),
        new("Notes", r => r.Notes = null, r => r.Notes = "abdomen", r => r.Notes),
    ];

    private static readonly Case<Note>[] RemarkCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Text", r => r.Text = "swam", r => r.Text = "ran 5 km", r => r.Text),
        new("EventType", r => r.EventType = "Question", r => r.EventType = "Announcement", r => r.EventType),
        new("EventType", r => r.EventType = null, r => r.EventType = "Announcement", r => r.EventType),
        new("IsAnnouncement", r => r.IsAnnouncement = true, _ => { }, r => r.IsAnnouncement),
    ];

    private static readonly Case<TempBasal>[] BasalCases =
    [
        new("EndTimestamp", r => r.EndTimestamp = Noon.AddMinutes(30), r => r.EndTimestamp = Noon.AddHours(2), r => r.EndTimestamp - r.StartTimestamp),
        new("EndTimestamp", r => r.EndTimestamp = null, r => r.EndTimestamp = Noon.AddHours(2), r => r.EndTimestamp - r.StartTimestamp),
        new("Rate", r => r.Rate = 0.3, r => r.Rate = 0.5, r => r.Rate),
        new("Rate", r => r.Rate = 0, r => r.Rate = 0.5, r => r.Rate),
    ];

    private static readonly Case<BasalInjection>[] InjectionCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Units", r => r.Units = 24, r => r.Units = 22, r => r.Units),
        new("InsulinContext", r => r.InsulinContext = Insulin(Fiasp, 3), r => r.InsulinContext = Insulin(Humalog, 5), r => r.InsulinContext),
        new("Notes", r => r.Notes = "right", r => r.Notes = "abdomen", r => r.Notes),
    ];

    private static readonly Case<SensorGlucose>[] ReadingCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Mgdl", r => (r.Mgdl, r.OutsideSensorRange) = (85, null), r => r.Mgdl = 40, r => (r.Mgdl, r.OutsideSensorRange)),
        new("Mgdl", r => r.SmoothedMgdl = 41, r => r.SmoothedMgdl = 42, r => (r.Mgdl, r.SmoothedMgdl)),
        new("Direction", r => r.Direction = GlucoseDirection.SingleUp, r => r.Direction = GlucoseDirection.SingleDown, r => r.Direction),
        new("TrendRate", r => r.TrendRate = 2, r => r.TrendRate = -2, r => r.TrendRate),
        new("Noise", r => r.Noise = 2, r => r.Noise = 3, r => r.Noise),
        new("Filtered", r => r.Filtered = 200, r => r.Filtered = 300, r => r.Filtered),
        new("Unfiltered", r => r.Unfiltered = 201, r => r.Unfiltered = 301, r => r.Unfiltered),
        new("Delta", r => r.Delta = 5, r => r.Delta = -5, r => r.Delta),
        new("Quality", r => r.Quality = SensorGlucoseQuality.Valid, r => r.Quality = SensorGlucoseQuality.Invalid, r => r.Quality),
    ];

    private static readonly Case<MeterGlucose>[] MeterReadingCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Mgdl", r => r.Mgdl = 100, r => r.Mgdl = 130, r => r.Mgdl),
    ];

    private static readonly Case<Calibration>[] FormulaCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("Slope", r => r.Slope = 900, r => r.Slope = 850, r => (r.Slope, r.Intercept, r.Scale)),
        new("Slope", r => r.Intercept = 31000, r => r.Intercept = 32000, r => (r.Slope, r.Intercept, r.Scale)),
        new("Slope", r => r.Scale = 0.9, r => r.Scale = 1.1, r => (r.Slope, r.Intercept, r.Scale)),
    ];

    private static readonly Case<BolusCalculation>[] CalculationCases =
    [
        new("Timestamp", r => r.Timestamp = Noon.AddMinutes(7), r => r.Timestamp = Noon.AddHours(-5), r => r.Timestamp),
        new("BloodGlucoseInput", r => r.BloodGlucoseInput = 170, r => r.BloodGlucoseInput = 190, r => (r.BloodGlucoseInput, r.BloodGlucoseInputSource)),
        new("BloodGlucoseInput", r => r.BloodGlucoseInputSource = "Sensor", r => r.BloodGlucoseInputSource = "Manual",
            r => (r.BloodGlucoseInput, r.BloodGlucoseInputSource)),
        new("CarbInput", r => r.CarbInput = 30, r => r.CarbInput = 50, r => r.CarbInput),
        new("InsulinOnBoard", r => r.InsulinOnBoard = 2, r => r.InsulinOnBoard = 3, r => r.InsulinOnBoard),
        new("InsulinRecommendation", r => r.InsulinRecommendation = 6, r => r.InsulinRecommendation = 7, Recommended),
        new("InsulinRecommendation", r => r.InsulinRecommendationForCorrection = 2, r => r.InsulinRecommendationForCorrection = 3, Recommended),
        new("InsulinRecommendation", r => r.InsulinRecommendationForCarbs = 3, r => r.InsulinRecommendationForCarbs = 2, Recommended),
        new("CarbRatio", r => r.CarbRatio = 8, r => r.CarbRatio = 12, r => r.CarbRatio),
        new("CalculationType", r => r.CalculationType = CalculationType.Manual, r => r.CalculationType = CalculationType.Automatic, r => r.CalculationType),
        new("InsulinProgrammed", r => r.InsulinProgrammed = 6, r => r.InsulinProgrammed = 7, r => r.InsulinProgrammed),
        new("EnteredInsulin", r => r.EnteredInsulin = 6, r => r.EnteredInsulin = 7, r => r.EnteredInsulin),
        new("SplitNow", r => r.SplitNow = 50, r => r.SplitNow = 70, r => (r.SplitNow, r.SplitExt)),
        new("SplitNow", r => r.SplitExt = 50, r => r.SplitExt = 30, r => (r.SplitNow, r.SplitExt)),
        new("PreBolus", r => r.PreBolus = 10, r => r.PreBolus = 20, r => r.PreBolus),
    ];

    private static object? Recommended(BolusCalculation r) =>
        (r.InsulinRecommendation, r.InsulinRecommendationForCorrection, r.InsulinRecommendationForCarbs);

    /// <summary>The start and the length are two fields, and the end follows from both.</summary>
    [Theory]
    [InlineData(3, 60, "Timestamp", 3, 120)]
    [InlineData(0, 30, "EndTimestamp", -5, 30)]
    [InlineData(3, 30, "EndTimestamp,Timestamp", 3, 30)]
    public async Task A_temp_basal_keeps_the_start_and_the_length_a_person_set_each_by_itself(
        int startsAt, int minutes, string fields, int expectedStart, int expectedMinutes)
    {
        foreach (var path in Enum.GetValues<Path>())
        {
            await _context.TempBasals.IgnoreQueryFilters().ExecuteDeleteAsync();
            ActAsTheConnector();
            await WriteAsync(_tempBasals, Path.SyncBatch, Basal());
            ActAsAPerson();
            await WriteAsync(_tempBasals, Path.ById, At(startsAt, minutes));
            (await StoredAsync(_tempBasals)).EditedFields.Should().Equal(fields.Split(','));

            ActAsTheConnector();
            await WriteAsync(_tempBasals, path, At(-5, 120));

            var stored = await StoredAsync(_tempBasals);
            (stored.StartTimestamp, stored.EndTimestamp).Should().Be(
                (Noon.AddHours(expectedStart), Noon.AddHours(expectedStart).AddMinutes(expectedMinutes)));
        }

        static TempBasal At(int hours, int length)
        {
            var basal = Basal();
            (basal.StartTimestamp, basal.EndTimestamp) = (Noon.AddHours(hours), Noon.AddHours(hours).AddMinutes(length));
            return basal;
        }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_suspension_a_person_made_a_basal_stays_one(Path path)
    {
        static TempBasal Suspension()
        {
            var suspension = Basal();
            (suspension.Rate, suspension.Origin, suspension.OriginEvidence) =
                (0, TempBasalOrigin.Suspended, TempBasalOriginEvidence.Reported);
            return suspension;
        }

        ActAsTheConnector();
        await WriteAsync(_tempBasals, Path.SyncBatch, Suspension());
        ActAsAPerson();
        var edit = Suspension();
        (edit.Rate, edit.Origin) = (0.3, TempBasalOrigin.Manual);
        await WriteAsync(_tempBasals, Path.ById, edit);

        ActAsTheConnector();
        await WriteAsync(_tempBasals, path, Suspension());

        var stored = await StoredAsync(_tempBasals);
        (stored.Rate, stored.Origin).Should().Be((0.3, TempBasalOrigin.Manual));
    }

    /// <summary>A client sends the length in minutes, which can come back a tick short of the seconds stored.</summary>
    [Fact]
    public async Task An_edit_of_the_rate_alone_leaves_the_length_to_the_source()
    {
        ActAsTheConnector();
        var sent = Basal();
        sent.EndTimestamp = Noon.AddSeconds(2096);
        await WriteAsync(_tempBasals, Path.SyncBatch, sent);

        ActAsAPerson();
        var edit = Basal();
        (edit.EndTimestamp, edit.Rate) = (Noon.AddSeconds(2096).AddTicks(-1), 0.3);
        await WriteAsync(_tempBasals, Path.ById, edit);

        (await StoredAsync(_tempBasals)).EditedFields.Should().Equal("Rate");
    }

    public static TheoryData<string, int, Path> Edits()
    {
        var data = new TheoryData<string, int, Path>();
        foreach (var path in Enum.GetValues<Path>())
        {
            foreach (var (type, count) in new[]
                     {
                         ("bolus", BolusCases.Length), ("carbs", CarbCases.Length),
                         ("check", CheckCases.Length), ("device event", ChangeCases.Length),
                         ("note", RemarkCases.Length), ("temp basal", BasalCases.Length), ("injection", InjectionCases.Length),
                         ("reading", ReadingCases.Length),
                     })
                for (var i = 0; i < count; i++)
                    data.Add(type, i, path);
        }

        // A source sends these with no sync key, so a stored one is found by its legacy id alone.
        foreach (var path in new[] { Path.ByLegacyId, Path.ById })
        {
            foreach (var (type, count) in new[]
                     {
                         ("meter reading", MeterReadingCases.Length), ("calibration", FormulaCases.Length),
                         ("calculation", CalculationCases.Length),
                     })
                for (var i = 0; i < count; i++)
                    data.Add(type, i, path);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public Task A_field_a_person_changed_keeps_their_value_and_every_other_field_follows_the_source(string type, int index, Path path) =>
        type switch
        {
            "bolus" => KeepsOnlyTheEditAsync(_boluses, Bolus, BolusCases, index, path),
            "carbs" => KeepsOnlyTheEditAsync(_carbIntakes, Carbs, CarbCases, index, path),
            "check" => KeepsOnlyTheEditAsync(_bgChecks, Check, CheckCases, index, path),
            "note" => KeepsOnlyTheEditAsync(_notes, Remark, RemarkCases, index, path),
            "temp basal" => KeepsOnlyTheEditAsync(_tempBasals, Basal, BasalCases, index, path),
            "injection" => KeepsOnlyTheEditAsync(_injections, Injection, InjectionCases, index, path),
            "reading" => KeepsOnlyTheEditAsync(_readings, Reading, ReadingCases, index, path),
            "meter reading" => KeepsOnlyTheEditAsync(_meterReadings, MeterReading, MeterReadingCases, index, path),
            "calibration" => KeepsOnlyTheEditAsync(_calibrations, Formula, FormulaCases, index, path),
            "calculation" => KeepsOnlyTheEditAsync(_calculations, Calculation, CalculationCases, index, path),
            _ => KeepsOnlyTheEditAsync(_deviceEvents, Change, ChangeCases, index, path),
        };

    private async Task KeepsOnlyTheEditAsync<TModel, TEntity>(
        V4RepositoryBase<TModel, TEntity> repository, Func<TModel> record, Case<TModel>[] cases, int index, Path path)
        where TModel : class, IV4Record, IPersonEditable
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped
    {
        var edited = cases[index];
        ActAsTheConnector();
        await WriteAsync(repository, Path.SyncBatch, record());

        ActAsAPerson();
        var edit = record();
        edited.Edit(edit);
        await WriteAsync(repository, Path.ById, edit);
        (await StoredAsync(repository)).EditedFields.Should().Equal(edited.Field);

        ActAsTheConnector();
        var correction = Corrected(record, cases);
        await WriteAsync(repository, path, Corrected(record, cases));

        var stored = await StoredAsync(repository);
        edited.Read(stored).Should().Be(edited.Read(edit));
        stored.EditedFields.Should().Equal(edited.Field);
        foreach (var other in cases.Where(c => c.Field != edited.Field))
            other.Read(stored).Should().Be(other.Read(correction), "{0} was not edited", other.Field);
    }

    private static T Corrected<T>(Func<T> record, IEnumerable<Case<T>> cases)
    {
        var corrected = record();
        foreach (var field in cases)
            field.Correct(corrected);
        return corrected;
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_record_nobody_edited_follows_its_source_whole(Path path)
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());

        var correction = Corrected(Bolus, BolusCases);
        await WriteAsync(_boluses, path, correction);

        var stored = await StoredAsync(_boluses);
        stored.EditedFields.Should().BeNull();
        foreach (var field in BolusCases)
            field.Read(stored).Should().Be(field.Read(correction));
    }

    public static TheoryData<string, bool> ResumeEdits => new()
    {
        { "bolus", true }, { "carbs", true }, { "check", true }, { "event", true }, { "injection", true }, { "note", true },
        { "bolus", false }, { "carbs", false }, { "check", false }, { "event", false }, { "injection", false }, { "note", false },
        { "meter reading", true }, { "calibration", true }, { "calculation", true },
        { "meter reading", false }, { "calibration", false }, { "calculation", false },
    };

    /// <summary>
    /// The point a sync goes on from, through a person's own edit: a moved record leaves it, an edit of another
    /// field does not.
    /// </summary>
    [Theory]
    [MemberData(nameof(ResumeEdits))]
    public Task Only_a_time_a_person_set_leaves_the_resume_point(string type, bool moves) =>
        type switch
        {
            "bolus" => ResumesAsync(_boluses, Bolus, r => r.Insulin = 9, moves),
            "carbs" => ResumesAsync(_carbIntakes, Carbs, r => r.CarbTime = 9, moves),
            "injection" => ResumesAsync(_injections, Injection, r => r.Units = 9, moves),
            "meter reading" => ResumesAsync(_meterReadings, MeterReading, r => r.Mgdl = 9, moves),
            "calibration" => ResumesAsync(_calibrations, Formula, r => r.Slope = 9, moves),
            "calculation" => ResumesAsync(_calculations, Calculation, r => r.CarbInput = 9, moves),
            "note" => ResumesAsync(_notes, Remark, r => r.Text = "other", moves),
            "check" => ResumesAsync(_bgChecks, Check, r => r.Glucose = 9, moves),
            _ => ResumesAsync(_deviceEvents, Change, r => r.Notes = "other", moves),
        };

    private async Task ResumesAsync<TModel, TEntity>(
        V4RepositoryBase<TModel, TEntity> repository, Func<TModel> record, Action<TModel> editOther, bool moves)
        where TModel : V4RecordBase, IPersonEditable
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped
    {
        ActAsTheConnector();
        await WriteAsync(repository, Path.SyncBatch, record());
        ActAsAPerson();
        var edit = record();
        if (moves)
            edit.Timestamp = Noon.AddHours(3);
        else
            editOther(edit);
        await WriteAsync(repository, Path.ById, edit);

        (await StoredAsync(repository)).EditedFields.Should().ContainSingle();
        (await repository.GetLatestTimestampAsync(Source, DateTime.MaxValue)).Should().Be(moves ? null : Noon);
        (await repository.GetMovedResumePointAsync(Source)).Should().Be(moves ? Noon.AddHours(3) : null);
        (await repository.GetMovedResumePointAsync("other")).Should().BeNull();
    }

    [Fact]
    public async Task Two_edits_keep_both_fields_and_an_edit_of_nothing_keeps_none()
    {
        ActAsTheConnector();
        await WriteAsync(_carbIntakes, Path.SyncBatch, Carbs());

        ActAsAPerson();
        await WriteAsync(_carbIntakes, Path.ById, Carbs());
        (await StoredAsync(_carbIntakes)).EditedFields.Should().BeNull();
        var edit = Carbs();
        edit.Carbs = 30;
        await WriteAsync(_carbIntakes, Path.ById, edit);
        edit = Carbs();
        (edit.Carbs, edit.Timestamp) = (30, Noon.AddMinutes(5));
        await WriteAsync(_carbIntakes, Path.ById, edit);

        ActAsTheConnector();
        await WriteAsync(_carbIntakes, Path.SyncBatch, Corrected(Carbs, CarbCases));

        var stored = await StoredAsync(_carbIntakes);
        (stored.Carbs, stored.Timestamp, stored.FatGrams).Should().Be((30, Noon.AddMinutes(5), 30));
        stored.EditedFields.Should().Equal("Carbs", "Timestamp");
    }

    [Theory]
    [InlineData(AuthType.SessionCookie, null, true)]
    [InlineData(AuthType.LegacyJwt, null, true)]
    [InlineData(AuthType.RemoteSession, null, true)]
    [InlineData(AuthType.PlatformAccess, null, true)]
    [InlineData(AuthType.LegacyJwt, "grant", false)]
    [InlineData(AuthType.OAuthAccessToken, "grant", false)]
    [InlineData(AuthType.ApiKey, "grant", false)]
    [InlineData(AuthType.DirectGrant, "grant", false)]
    [InlineData(AuthType.DirectGrant, null, false)]
    [InlineData(AuthType.InstanceKey, null, false)]
    [InlineData(AuthType.None, null, false)]
    public async Task Only_a_signed_in_person_edits(AuthType authType, string? grant, bool keeps)
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());

        ActAs(authType, grant is null ? null : Guid.NewGuid());
        var write = Bolus();
        write.Insulin = 3;
        await WriteAsync(_boluses, Path.ById, write);

        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());

        (await StoredAsync(_boluses)).Insulin.Should().Be(keeps ? 3 : 4);
    }

    [Fact]
    public void A_signed_in_request_with_no_subject_is_no_person()
    {
        ActAsAPerson();
        _actor.SubjectId = null;

        _actor.IsPerson().Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_write_of_the_connector_itself_is_no_edit(Path path)
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        var first = Bolus();
        first.Insulin = 3;
        await WriteAsync(_boluses, path, first);

        await WriteAsync(_boluses, path, Bolus());

        var stored = await StoredAsync(_boluses);
        (stored.Insulin, stored.EditedFields).Should().Be((4, null));
    }

    [Fact]
    public async Task An_apps_write_replaces_the_edit_of_the_field_it_changes_and_no_other()
    {
        ActAsTheConnector();
        await WriteAsync(_carbIntakes, Path.SyncBatch, Carbs());
        ActAsAPerson();
        var edit = Carbs();
        (edit.Carbs, edit.AbsorptionTime, edit.FatGrams) = (30, 240, 20);
        await WriteAsync(_carbIntakes, Path.ById, edit);

        ActAs(AuthType.OAuthAccessToken, Guid.NewGuid());
        (edit.Carbs, edit.FatGrams) = (35, null);
        await WriteAsync(_carbIntakes, Path.ById, edit);
        var stored = await StoredAsync(_carbIntakes);
        (stored.Carbs, stored.FatGrams).Should().Be((35, null));
        stored.EditedFields.Should().Equal("AbsorptionTime");

        ActAsTheConnector();
        await WriteAsync(_carbIntakes, Path.SyncBatch, Carbs());
        stored = await StoredAsync(_carbIntakes);
        (stored.Carbs, stored.FatGrams, stored.AbsorptionTime).Should().Be((40, 10, 240));
    }

    [Theory]
    [InlineData(DataSources.AndroidAps)]
    [InlineData(DataSources.ManualEntry)]
    [InlineData(DataSources.NightscoutApiImport)]
    public async Task A_record_no_connector_stored_keeps_no_edits(string source)
    {
        Bolus From()
        {
            var bolus = Bolus();
            bolus.DataSource = source;
            return bolus;
        }

        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, From());
        ActAsAPerson();
        var edit = From();
        edit.Insulin = 3;
        await WriteAsync(_boluses, Path.ById, edit);

        var stored = await StoredAsync(_boluses);
        (stored.Insulin, stored.EditedFields).Should().Be((3, null));
    }

    /// <summary>A client can leave these fields out, so its edit of another field clears them.</summary>
    [Fact]
    public async Task A_field_the_edit_left_out_is_not_the_persons_and_the_source_fills_it_again()
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        await WriteAsync(_carbIntakes, Path.SyncBatch, Carbs());

        ActAsAPerson();
        await WriteAsync(_boluses, Path.ById, new Bolus
        {
            Timestamp = Noon,
            Insulin = 3,
            Programmed = 5,
            Delivered = 4,
            Duration = 10,
            InsulinType = "Humalog",
            LegacyId = LegacyId,
            PatientDeviceId = PumpA,
        });
        await WriteAsync(_carbIntakes, Path.ById, new CarbIntake
        {
            Timestamp = Noon,
            Carbs = 30,
            CarbTime = 5,
            AbsorptionTime = 180,
            LegacyId = LegacyId,
        });
        (await StoredAsync(_boluses)).EditedFields.Should().Equal("Insulin");
        (await StoredAsync(_carbIntakes)).EditedFields.Should().Equal("Carbs");

        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        await WriteAsync(_carbIntakes, Path.SyncBatch, Carbs());

        var bolus = await StoredAsync(_boluses);
        (bolus.Insulin, bolus.UtcOffset, bolus.Unabsorbed, bolus.BolusType, bolus.Device)
            .Should().Be((3, 60, 1, BolusType.Normal, "pump"));
        bolus.InsulinContext.Should().Be(Insulin(Humalog, 4));
        var carbs = await StoredAsync(_carbIntakes);
        (carbs.Carbs, carbs.UtcOffset, carbs.FatGrams, carbs.ProteinGrams).Should().Be((30, 60, 10, 12));
    }

    /// <summary>A client can fill in its own offset, and the server attributes an unattributed record.</summary>
    [Fact]
    public async Task An_offset_and_a_device_an_edit_filled_in_are_not_the_persons()
    {
        Bolus Unattributed()
        {
            var bolus = Bolus();
            (bolus.UtcOffset, bolus.PatientDeviceId) = (null, null);
            return bolus;
        }

        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Unattributed());
        ActAsAPerson();
        var edit = Unattributed();
        (edit.Insulin, edit.UtcOffset, edit.PatientDeviceId) = (3, 60, PumpA);
        await WriteAsync(_boluses, Path.ById, edit);
        (await StoredAsync(_boluses)).EditedFields.Should().Equal("Insulin");

        ActAsTheConnector();
        var again = Unattributed();
        again.PatientDeviceId = PumpB;
        await WriteAsync(_boluses, Path.SyncBatch, again);

        var stored = await StoredAsync(_boluses);
        (stored.Insulin, stored.UtcOffset, stored.PatientDeviceId).Should().Be((3, null, PumpB));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_apps_write_of_the_same_insulin_leaves_it_the_persons(bool named)
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        ActAsAPerson();
        var edit = Bolus();
        (edit.InsulinType, edit.InsulinContext) = ("Fiasp", Insulin(Fiasp, 3));
        await WriteAsync(_boluses, Path.ById, edit);

        ActAs(AuthType.OAuthAccessToken, Guid.NewGuid());
        (edit.Timestamp, edit.InsulinContext) = (Noon.AddMinutes(1), named ? Insulin(Fiasp, 4) : null);
        await WriteAsync(_boluses, Path.ById, edit);
        (await StoredAsync(_boluses)).EditedFields.Should().Equal("InsulinType");

        ActAs(AuthType.OAuthAccessToken, Guid.NewGuid());
        (edit.InsulinType, edit.InsulinContext) = ("Humalog", Insulin(Humalog, 4));
        await WriteAsync(_boluses, Path.ById, edit);
        (await StoredAsync(_boluses)).EditedFields.Should().BeNull();
    }

    /// <summary>A client can send the insulin's name without its settings.</summary>
    [Theory]
    [InlineData(AuthType.SessionCookie, null)]
    [InlineData(AuthType.OAuthAccessToken, "grant")]
    public async Task A_later_edit_that_leaves_out_the_insulin_settings_a_person_chose_does_not_clear_them(AuthType authType, string? grant)
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        ActAsAPerson();
        var edit = Bolus();
        (edit.InsulinType, edit.InsulinContext, edit.Unabsorbed) = ("Fiasp", Insulin(Fiasp, 3), 2);
        await WriteAsync(_boluses, Path.ById, edit);

        ActAs(authType, grant is null ? null : Guid.NewGuid());
        (edit.Timestamp, edit.InsulinContext) = (Noon.AddMinutes(1), null);
        await WriteAsync(_boluses, Path.ById, edit);

        var stored = await StoredAsync(_boluses);
        (stored.Timestamp, stored.InsulinType, stored.InsulinContext).Should().Be((Noon.AddMinutes(1), "Fiasp", Insulin(Fiasp, 3)));
        stored.EditedFields.Should().Contain("InsulinType");
    }

    [Fact]
    public async Task A_later_edit_that_leaves_out_what_a_person_set_keeps_it()
    {
        ActAsTheConnector();
        await WriteAsync(_carbIntakes, Path.SyncBatch, Carbs());
        ActAsAPerson();
        var edit = Carbs();
        edit.FatGrams = 20;
        await WriteAsync(_carbIntakes, Path.ById, edit);
        (edit.Carbs, edit.FatGrams) = (30, null);
        await WriteAsync(_carbIntakes, Path.ById, edit);

        var stored = await StoredAsync(_carbIntakes);
        (stored.Carbs, stored.FatGrams).Should().Be((30, 20));
        stored.EditedFields.Should().Equal("Carbs", "FatGrams");
    }

    /// <summary>The values of one group are the person's together, so no sync would fill the ones their edit left out.</summary>
    [Fact]
    public async Task An_edit_of_one_value_of_a_group_keeps_the_stored_values_it_leaves_out()
    {
        ActAsTheConnector();
        await WriteAsync(_calibrations, Path.ByLegacyId, Formula());
        await WriteAsync(_calculations, Path.ByLegacyId, Calculation());

        ActAsAPerson();
        await WriteAsync(_calibrations, Path.ById, new Calibration { Timestamp = Noon, Slope = 900, LegacyId = LegacyId });
        await WriteAsync(_calculations, Path.ById, new BolusCalculation
        {
            Timestamp = Noon,
            BloodGlucoseInput = 170,
            InsulinRecommendation = 6,
            SplitNow = 50,
            LegacyId = LegacyId,
        });

        var formula = await StoredAsync(_calibrations);
        (formula.Slope, formula.Intercept, formula.Scale).Should().Be((900, 30000, 1));
        formula.EditedFields.Should().Equal("Slope");
        var calculation = await StoredAsync(_calculations);
        (calculation.BloodGlucoseInput, calculation.BloodGlucoseInputSource).Should().Be((170, "Finger"));
        Recommended(calculation).Should().Be(((double?)6, (double?)1, (double?)4));
        (calculation.SplitNow, calculation.SplitExt).Should().Be((50, 40));
        calculation.EditedFields.Should().Equal("BloodGlucoseInput", "InsulinRecommendation", "SplitNow");
    }

    [Theory]
    [InlineData(1d, 4d)]
    [InlineData(null, null)]
    public async Task An_edit_of_one_part_of_a_recommendation_makes_the_whole_again(double? forCorrection, double? whole)
    {
        var sent = Calculation();
        sent.InsulinRecommendationForCorrection = forCorrection;
        ActAsTheConnector();
        await WriteAsync(_calculations, Path.ByLegacyId, sent);

        ActAsAPerson();
        await WriteAsync(_calculations, Path.ById, new BolusCalculation { Timestamp = Noon, InsulinRecommendationForCarbs = 3, LegacyId = LegacyId });

        Recommended(await StoredAsync(_calculations)).Should().Be((whole, forCorrection, (double?)3));
    }

    [Fact]
    public async Task A_sync_that_read_the_row_before_an_edit_does_not_write_over_it()
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        await using var sync = _db.CreateContext();
        (await sync.Boluses.SingleAsync()).Insulin = 5;

        ActAsAPerson();
        var edit = Bolus();
        edit.Insulin = 3;
        await WriteAsync(_boluses, Path.ById, edit);

        await sync.Invoking(s => s.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await StoredAsync(_boluses)).Insulin.Should().Be(3);
    }

    [Fact]
    public async Task The_same_insulin_with_the_settings_of_today_is_no_edit_of_it()
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());

        ActAsAPerson();
        var edit = Bolus();
        (edit.Insulin, edit.InsulinType, edit.InsulinContext) = (3, "My Humalog", Insulin(Humalog, 5));
        await WriteAsync(_boluses, Path.ById, edit);

        (await StoredAsync(_boluses)).EditedFields.Should().Equal("Insulin");
    }

    [Theory]
    [InlineData(null, "Unknown", true)]
    [InlineData("Unknown", "", true)]
    [InlineData(null, "Fiasp", false)]
    [InlineData("Fiasp", "Unknown", false)]
    public async Task A_name_for_an_insulin_that_had_none_is_an_edit_of_it(string? type, string snapshotName, bool isEdit)
    {
        var unlinked = Insulin(Guid.Empty, 4) with { InsulinName = snapshotName };
        ActAsTheConnector();
        var bolus = Bolus();
        (bolus.InsulinType, bolus.InsulinContext) = (type, unlinked);
        await WriteAsync(_boluses, Path.SyncBatch, bolus);

        ActAsAPerson();
        var edit = Bolus();
        (edit.InsulinType, edit.InsulinContext) = ("fiasp", unlinked);
        await WriteAsync(_boluses, Path.ById, edit);

        (await StoredAsync(_boluses)).EditedFields.Should().BeEquivalentTo(isEdit ? ["InsulinType"] : null);
    }

    [Fact]
    public async Task What_a_form_fills_in_for_an_absent_unit_or_kind_of_reading_is_no_edit()
    {
        ActAsTheConnector();
        var check = Check();
        (check.Units, check.GlucoseType) = (null, null);
        await WriteAsync(_bgChecks, Path.SyncBatch, check);

        ActAsAPerson();
        var edit = Check();
        edit.Timestamp = Noon.AddMinutes(1);
        await WriteAsync(_bgChecks, Path.ById, edit);

        (await StoredAsync(_bgChecks)).EditedFields.Should().Equal("Timestamp");
    }

    [Fact]
    public async Task A_time_stored_below_the_millisecond_and_sent_back_at_it_is_no_edit()
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        await _context.Boluses.ExecuteUpdateAsync(b => b.SetProperty(e => e.Timestamp, Noon.AddTicks(4560)));

        ActAsAPerson();
        await WriteAsync(_boluses, Path.ById, Bolus());

        (await StoredAsync(_boluses)).EditedFields.Should().BeNull();
    }

    [Fact]
    public async Task A_sync_that_differs_from_the_row_only_in_what_a_person_changed_writes_and_announces_nothing()
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        ActAsAPerson();
        var edit = Bolus();
        edit.Timestamp = Noon.AddMinutes(7);
        await WriteAsync(_boluses, Path.ById, edit);
        _published.Clear();

        ActAsTheConnector();
        (await _boluses.BulkCreateAsync([Bolus()], WriteOrigin.Live)).Unchanged.Should().ContainSingle();
        _context.ChangeTracker.Clear();
        (await _boluses.BulkUpsertAsync([Bolus()], WriteOrigin.Live)).Unchanged.Should().ContainSingle();

        _published.SelectMany(b => b.Changes).Should().BeEmpty();
    }

    /// <summary>An edit of something else can leave the insulin out, or send its newer settings.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_of_an_injection_that_names_no_other_insulin_leaves_the_insulin_to_the_source(bool sendsIt)
    {
        ActAsTheConnector();
        await WriteAsync(_injections, Path.SyncBatch, Injection());
        ActAsAPerson();
        var edit = Injection();
        (edit.Units, edit.InsulinContext) = (18, sendsIt ? Insulin(Humalog, 6) : null);
        await WriteAsync(_injections, Path.ById, edit);

        ActAsTheConnector();
        await WriteAsync(_injections, Path.SyncBatch, Corrected(Injection, InjectionCases));

        var stored = await StoredAsync(_injections);
        (stored.Units, stored.InsulinContext).Should().Be((18, Insulin(Humalog, 5)));
        stored.EditedFields.Should().Equal("Units");
    }

    [Fact]
    public async Task A_meal_half_the_history_clamp_hides_keeps_the_edit()
    {
        ActAsTheConnector();
        await WriteAsync(_carbIntakes, Path.SyncBatch, Carbs());
        ActAsAPerson();
        var edit = Carbs();
        edit.Carbs = 30;
        await WriteAsync(_carbIntakes, Path.ById, edit);
        var id = (await StoredAsync(_carbIntakes)).Id;

        ActAsTheConnector();
        _context.ChangeTracker.Clear();
        await _carbIntakes.UpdateMealHalvesAsync([(id, Corrected(Carbs, CarbCases))], WriteOrigin.Live);

        var stored = await StoredAsync(_carbIntakes);
        (stored.Carbs, stored.FatGrams).Should().Be((30, 30));
    }

    [Fact]
    public async Task A_delete_by_the_source_removes_an_edited_record()
    {
        ActAsTheConnector();
        await WriteAsync(_boluses, Path.SyncBatch, Bolus());
        ActAsAPerson();
        var edit = Bolus();
        edit.Timestamp = Noon.AddMinutes(7);
        await WriteAsync(_boluses, Path.ById, edit);

        ActAsTheConnector();
        (await _boluses.DeleteFromSourceAsync(Source, [LegacyId], WriteOrigin.Live)).Should().Be(1);

        (await _context.Boluses.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public void The_names_of_edited_fields_never_reach_the_wire()
    {
        object[] records =
        [
            new Bolus { EditedFields = ["Insulin"] }, new CarbIntake { EditedFields = ["Carbs"] },
            new BGCheck { EditedFields = ["Glucose"] }, new DeviceEvent { EditedFields = ["Notes"] },
            new Note { EditedFields = ["Text"] }, new BasalInjection { EditedFields = ["Units"] }, new TempBasal { EditedFields = ["Rate"] },
            new SensorGlucose { EditedFields = ["Mgdl"] }, new MeterGlucose { EditedFields = ["Mgdl"] },
            new Calibration { EditedFields = ["Slope"] }, new BolusCalculation { EditedFields = ["CarbInput"] },
        ];

        foreach (var record in records)
            JsonSerializer.Serialize(record).Should().NotContainEquivalentOf("editedFields");
    }

    /// <summary>
    /// The columns a person's edit never holds, so they follow the source. A new column of one of these tables goes
    /// here, or into the fields of <see cref="PersonEdits"/> and the cases above.
    /// </summary>
    private static readonly HashSet<string> FollowTheSource =
    [
        "Id", "TenantId", "Device", "App", "DataSource", "WriterGrantId", "CorrelationId", "LegacyId", "SyncIdentifier",
        "UtcOffset", "PatientDeviceId", "SysCreatedAt", "SysUpdatedAt", "DeletedAt", "AdditionalPropertiesJson", "EditedFields", "IsDuplicate",
        "WrittenLive", "WriteBackSentFingerprint", "StayedCopyIds", "UpstreamFingerprint", "DeviceId", "PumpRecordId",
        "BolusCalculationId", "ApsSnapshotId", "IsInferred", "InferenceHidden", "LatestPossibleMills",
        "LegacyIdHash", "SplitCarbsHash", "CreatedBySubjectId", "Moved", "IsSecondaryStream", "Rssi", "Source", "SupersededById",
        "ReopenedIntoWindow", "CreatedAt", "UpdatedAt", "OriginalId", "EnteredBy", "OriginSource",
    ];

    [Theory]
    [InlineData(typeof(BolusEntity), "Timestamp,Insulin,Programmed,Delivered,BolusType,Automatic,BolusKind,Duration,ImmediateInsulin,InsulinType,InsulinContextJson,Unabsorbed")]
    [InlineData(typeof(CarbIntakeEntity), "Timestamp,Carbs,CarbTime,AbsorptionTime,FatGrams,ProteinGrams")]
    [InlineData(typeof(BGCheckEntity), "Timestamp,Glucose,Units,GlucoseType")]
    [InlineData(typeof(DeviceEventEntity), "Timestamp,EventType,Notes")]
    [InlineData(typeof(NoteEntity), "Timestamp,Text,EventType,IsAnnouncement")]
    [InlineData(typeof(TempBasalEntity), "Timestamp,EndTimestamp,Rate,ExtendedBolusRate,Percent,RateFromSchedule,Origin,OriginEvidence", "ScheduledRate,ReportedPercent,InsulinContextJson")]
    [InlineData(typeof(BasalInjectionEntity), "Timestamp,Units,InsulinContextJson,Notes")]
    [InlineData(typeof(SensorGlucoseEntity), "Timestamp,Mgdl,GlucoseProcessing,SmoothedMgdl,UnsmoothedMgdl,OutsideSensorRange,Direction,TrendRate,Noise,Filtered,Unfiltered,Delta,Quality,SensorStatus")]
    [InlineData(typeof(MeterGlucoseEntity), "Timestamp,Mgdl")]
    [InlineData(typeof(CalibrationEntity), "Timestamp,Slope,Intercept,Scale")]
    [InlineData(typeof(BolusCalculationEntity), "Timestamp,BloodGlucoseInput,BloodGlucoseInputSource,CarbInput,InsulinOnBoard,InsulinRecommendation,InsulinRecommendationForCorrection,InsulinRecommendationForCarbs,CarbRatio,CalculationType,InsulinProgrammed,EnteredInsulin,SplitNow,SplitExt,PreBolus")]
    [InlineData(typeof(StateSpanEntity), "StartTimestamp,EndTimestamp,State,Category,MetadataJson")]
    [InlineData(typeof(BodyWeightEntity), "Mills,WeightKg,BodyFatPercent,LeanMassKg")]
    [InlineData(typeof(HeartRateEntity), "Timestamp,Bpm,Accuracy", "Type")]
    [InlineData(typeof(StepCountEntity), "Timestamp,Metric", "Type")]
    [InlineData(typeof(FluidIntakeEntity), "Timestamp,VolumeMl")]
    [InlineData(typeof(SleepSessionEntity), "StartTime,EndTime,DurationMs,Timezone,Type,IsMainSleep,TotalSleepMs,TotalAwakeMs,DeepSleepMs,LightSleepMs,RemSleepMs,SleepLatencyMs,Efficiency,RestlessPeriods,SleepScore,AvgHeartRate,MinHeartRate,AvgHrv,AvgBreathRate,AvgSpo2,MetadataJson", "DetectionMethod,SourceDevice,SourceApp")]
    public void Every_column_is_a_persons_to_change_or_follows_the_source(Type entity, string editable, string followsToo = "")
    {
        var columns = _context.Model.FindEntityType(entity)!.GetProperties().Where(p => !p.IsShadowProperty()).Select(p => p.Name);

        columns.Where(c => !FollowTheSource.Contains(c) && !followsToo.Split(',').Contains(c)).Should().BeEquivalentTo(editable.Split(','));
    }

    /// <remarks>Two rows of the tables that keep an original id are never joined: they hold no duplicate links.</remarks>
    [Fact]
    public void Two_rows_of_one_record_join_their_edits_in_every_table_that_joins_rows()
    {
        foreach (var type in _context.Model.GetEntityTypes().Select(entity => entity.ClrType)
                     .Where(type => typeof(IPersonEditedEntity).IsAssignableFrom(type) && !typeof(IOriginalIdentified).IsAssignableFrom(type)))
        {
            var (kept, copy) = ((IPersonEditedEntity)Activator.CreateInstance(type)!, (IPersonEditedEntity)Activator.CreateInstance(type)!);
            copy.EditedFields = [nameof(IV4TimeSeriesEntity.Timestamp)];

            PersonEdits.Take(kept, copy, _ => false);

            kept.EditedFields.Should().Equal([nameof(IV4TimeSeriesEntity.Timestamp)], type.Name);
        }
    }

    /// <summary>Nightscout clients read the flag, and would take a basal a person set for one of the loop.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_automatic_flag_of_a_temp_basal_agrees_with_the_origin_a_person_set(bool onCopy)
    {
        TempBasalEntity Basal(string origin, string? kept, params string[] edited) => new()
        {
            DataSource = DataSources.NightscoutConnector,
            Rate = 1,
            Origin = origin,
            AdditionalPropertiesJson = kept,
            EditedFields = edited,
        };
        var row = onCopy
            ? Basal("Algorithm", "{\"automatic\":true,\"enteredBy\":\"loop\"}")
            : Basal("Manual", "{\"automatic\":false,\"enteredBy\":\"loop\"}", "Rate");

        if (onCopy)
            PersonEdits.Take(row, Basal("Manual", null, "Rate"), _ => false);
        else
            PersonEdits.Write(row, new SystemAuditContext(), () =>
                (row.Origin, row.AdditionalPropertiesJson) = ("Algorithm", "{\"automatic\":true,\"enteredBy\":\"loop\"}"));

        row.Origin.Should().Be("Manual");
        row.AdditionalPropertiesJson.Should().Be("{\"automatic\":false,\"enteredBy\":\"loop\"}");
    }

    [Fact]
    public void A_temp_basal_takes_the_start_the_length_and_the_rate_a_person_set_on_its_copy()
    {
        var at = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        TempBasalEntity Basal(DateTime start, int minutes, double rate, params string[] edited) => new()
        {
            Timestamp = start,
            EndTimestamp = start.AddMinutes(minutes),
            Rate = rate,
            Origin = "Manual",
            EditedFields = edited.Length == 0 ? null : edited,
        };

        var length = Basal(at, 30, 1);
        PersonEdits.Take(length, Basal(at.AddHours(3), 10, 2, "EndTimestamp"), _ => false);
        var all = Basal(at, 30, 1, "Rate");
        PersonEdits.Take(all, Basal(at.AddHours(3), 10, 2, "EndTimestamp", "Rate", "Timestamp"), properties => properties.Contains("Percent"));

        (length.Timestamp, length.EndTimestamp, length.Rate).Should().Be((at, at.AddMinutes(10), 1));
        (all.Timestamp, all.EndTimestamp, all.Rate).Should().Be((at.AddHours(3), at.AddHours(3).AddMinutes(10), 1));
        all.EditedFields.Should().Equal("EndTimestamp", "Rate", "Timestamp");
    }

    [Fact]
    public void The_rate_a_person_gave_an_extended_bolus_stays_when_its_source_sends_it_again()
    {
        var row = new TempBasalEntity
        {
            DataSource = DataSources.NightscoutConnector,
            Rate = 1.3,
            ExtendedBolusRate = 0.5,
            RateFromSchedule = true,
            Origin = "ExtendedBolus",
            EditedFields = ["Rate"],
        };

        PersonEdits.Write(row, new SystemAuditContext(), () => (row.Rate, row.ExtendedBolusRate) = (1.8, 1));

        (row.Rate, row.ExtendedBolusRate).Should().Be((1.3, 0.5));
    }

    public static TheoryData<Path> Paths() => [.. Enum.GetValues<Path>()];
}
