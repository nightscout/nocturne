using Nocturne.Core.Contracts.Entries;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Health;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Devices;
using Nocturne.API.Controllers.V4.Glucose;
using Nocturne.API.Controllers.V4.Health;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Base;

/// <summary>
/// The validation every V4 bulk create-or-update endpoint runs before it maps or persists
/// anything: the guards themselves, and the wording each endpoint gives them.
/// </summary>
[Trait("Category", "Unit")]
public class V4BulkValidationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IApsSnapshotRepository> _aps = new();

    private ApsSnapshotController ApsController() => WithContext(new ApsSnapshotController(_aps.Object, Mock.Of<ILoopClosedLoopStamper>(), Mock.Of<IEntryService>(), NullLogger<ApsSnapshotController>.Instance));

    private static TController WithContext<TController>(TController controller)
        where TController : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static void Rejected(ActionResult? result, string detail)
    {
        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(400);

        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(400);
        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be(detail);
    }

    private void NothingPersisted() => _aps.Verify(
        r => r.BulkCreateAsync(It.IsAny<IEnumerable<ApsSnapshot>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
        Times.Never);

    private static UpsertApsSnapshotRequest[] Snapshots(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new UpsertApsSnapshotRequest { Timestamp = T0.AddMinutes(i) })];

    // ── The guards, at a representative migrated endpoint ────────────

    [Fact]
    public async Task EmptyPayload_IsRejected()
    {
        Rejected((await ApsController().CreateApsSnapshots([])).Result, "APS snapshot data is required");
        NothingPersisted();
    }

    [Fact]
    public async Task NullPayload_IsRejected()
    {
        Rejected((await ApsController().CreateApsSnapshots(null!)).Result, "APS snapshot data is required");
        NothingPersisted();
    }

    [Fact]
    public async Task PayloadAtTheCap_IsAccepted()
    {
        _aps.Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<ApsSnapshot>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<ApsSnapshot> models, WriteOrigin _, CancellationToken _) => [.. models]);

        var result = await ApsController().CreateApsSnapshots(Snapshots(1000));

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
    }

    [Fact]
    public async Task PayloadOverTheCap_IsRejected()
    {
        Rejected(
            (await ApsController().CreateApsSnapshots(Snapshots(1001))).Result,
            "Bulk operations are limited to 1000 snapshots per request");
        NothingPersisted();
    }

    [Fact]
    public async Task UnsetTimestampOnAnyItem_IsRejectedAtItsIndex()
    {
        var requests = Snapshots(3);
        requests[2].Timestamp = default;

        Rejected(
            (await RegisteredValidators.On(ApsController()).CreateApsSnapshots(requests)).Result,
            "APS snapshot at index 2 is invalid: Timestamp: Timestamp is required");
        NothingPersisted();
    }

    [Fact]
    public async Task SyncIdentifierWithoutDataSource_IsRejectedAtItsIndex()
    {
        var requests = Snapshots(2);
        requests[1].SyncIdentifier = "upstream-42";

        Rejected(
            (await RegisteredValidators.On(ApsController()).CreateApsSnapshots(requests)).Result,
            "APS snapshot at index 1 is invalid: DataSource: DataSource is required when SyncIdentifier is supplied.");
        NothingPersisted();
    }

    [Fact]
    public async Task SyncIdentifierWithDataSource_IsAccepted()
    {
        _aps.Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<ApsSnapshot>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<ApsSnapshot> models, WriteOrigin _, CancellationToken _) => [.. models]);

        var requests = Snapshots(1);
        requests[0].DataSource = "trio";
        requests[0].SyncIdentifier = "upstream-42";

        var result = await RegisteredValidators.On(ApsController()).CreateApsSnapshots(requests);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
    }

    // ── The wording each endpoint gives them ────────────────────────

    /// <summary>
    /// The words every controller reached through
    /// <see cref="V4CrudControllerBase{TModel,TCreateRequest,TUpdateRequest,TRepository}"/> puts in its
    /// <c>bulk</c> rejections, pinned as literals rather than read back off the controller — a naming
    /// this table agrees with is a naming somebody chose.
    /// </summary>
    private static readonly Dictionary<Type, V4BulkNaming> ExpectedNaming = new()
    {
        [typeof(BasalInjectionController)] = new("Basal injection", "injections"),
        [typeof(BGCheckController)] = new("BG check", "checks"),
        [typeof(BolusCalculationController)] = new("Bolus calculation", "calculations"),
        [typeof(BolusController)] = new("Bolus", "boluses"),
        [typeof(CalibrationController)] = new("Calibration", "calibrations"),
        [typeof(CarbIntakeController)] = new("Carb intake", "intakes"),
        [typeof(DeviceEventController)] = new("Device event", "events"),
        [typeof(MeterGlucoseController)] = new("Meter glucose", "readings"),
        [typeof(NoteController)] = new("Note", "notes"),
        [typeof(SensorGlucoseController)] = new("Sensor glucose", "readings"),
        [typeof(TempBasalController)] = new("Temp basal", "temp basals"),
    };

    /// <summary>
    /// Drives every one of those controllers' own <c>bulk</c> action and checks the three rejections
    /// against <see cref="ExpectedNaming"/>. The bulk endpoints that do NOT come off that base are
    /// still named one at a time, below.
    /// </summary>
    [Theory]
    [MemberData(nameof(CrudControllers))]
    public async Task EveryCrudBulkEndpoint_NamesTheDataItTakes(Type controllerType)
    {
        var naming = BulkNamingOf(controllerType);

        naming.Should().Be(ExpectedNaming[controllerType]);
        naming.Subject.Should().MatchRegex("^[A-Z]", "the subject opens a sentence");
        naming.Plural.Should().Be(naming.Plural.ToLowerInvariant(), "the plural sits mid-sentence");

        Rejected(await DriveBulkAsync(controllerType, 0), $"{naming.Subject} data is required");
        Rejected(
            await DriveBulkAsync(controllerType, V4BulkValidation.MaxItems + 1),
            $"Bulk operations are limited to {V4BulkValidation.MaxItems} {naming.Plural} per request");
        Rejected(await DriveBulkAsync(controllerType, 1), $"{naming.Subject} at index 0 is invalid: Timestamp: Timestamp is required");
    }

    public static TheoryData<Type> CrudControllers()
    {
        var controllers = typeof(V4BulkValidation).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false } && DerivesFromCrudBase(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        controllers.Should().HaveCount(
            ExpectedNaming.Count, "a new CRUD controller ships with a reviewed row in ExpectedNaming");
        controllers.Should().OnlyContain(t => ExpectedNaming.ContainsKey(t));

        var data = new TheoryData<Type>();
        foreach (var type in controllers)
            data.Add(type);

        return data;
    }

    private static bool DerivesFromCrudBase(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(V4CrudControllerBase<,,,>))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Reads <c>BulkNaming</c> off an unconstructed controller and posts <paramref name="count"/>
    /// freshly-constructed requests to its <c>CreateBulk</c>. The getter returns a constant and the
    /// payload never clears validation, so no dependency is reached — several of these controllers
    /// take a <c>NocturneDbContext</c>, which has no mockable constructor.
    /// </summary>
    private static ControllerBase UnconstructedController(Type controllerType)
    {
        var controller = (ControllerBase)RuntimeHelpers.GetUninitializedObject(controllerType);
        return RegisteredValidators.On(controller);
    }

    private static V4BulkNaming BulkNamingOf(Type controllerType)
    {
        var property = controllerType.GetProperty("BulkNaming", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{controllerType.Name} declares no BulkNaming");

        return (V4BulkNaming)property.GetValue(UnconstructedController(controllerType))!;
    }

    private static async Task<ActionResult?> DriveBulkAsync(Type controllerType, int count)
    {
        var action = controllerType.GetMethod("CreateBulk")
            ?? throw new InvalidOperationException($"{controllerType.Name} exposes no CreateBulk");

        var requestType = action.GetParameters()[0].ParameterType.GetGenericArguments()[0];
        var payload = Array.CreateInstance(requestType, count);
        for (var i = 0; i < count; i++)
            payload.SetValue(Activator.CreateInstance(requestType), i);

        var task = (Task)action.Invoke(UnconstructedController(controllerType), [payload, CancellationToken.None])!;
        await task;

        var actionResultOfT = task.GetType().GetProperty("Result")!.GetValue(task)!;
        return (ActionResult?)actionResultOfT.GetType().GetProperty("Result")!.GetValue(actionResultOfT);
    }

    [Fact]
    public async Task EmptyPayload_NamesTheDataTheEndpointTakes()
    {
        Rejected((await ApsController().CreateApsSnapshots([])).Result, "APS snapshot data is required");
        Rejected((await PumpController().CreatePumpSnapshots([])).Result, "Pump snapshot data is required");
        Rejected((await UploaderController().CreateUploaderSnapshots([])).Result, "Uploader snapshot data is required");
    }

    [Fact]
    public async Task PayloadOverTheCap_NamesTheItemsTheEndpointTakes()
    {
        Rejected(
            (await PumpController().CreatePumpSnapshots(Fill(1001, () => new UpsertPumpSnapshotRequest()))).Result,
            "Bulk operations are limited to 1000 snapshots per request");
        Rejected(
            (await UploaderController().CreateUploaderSnapshots(Fill(1001, () => new UpsertUploaderSnapshotRequest()))).Result,
            "Bulk operations are limited to 1000 snapshots per request");
    }

    [Fact]
    public async Task ActivityBulk_OverTheCap_IsRejected()
    {
        var service = new Mock<IActivityService>();

        var result = await Activities(service).CreateActivities(Fill(1001, () => new UpsertActivityRequest()));

        Rejected(result.Result, "Bulk operations are limited to 1000 activity records per request");
        service.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ActivityBulk_NullPayload_IsRejected()
    {
        var service = new Mock<IActivityService>();

        var result = await Activities(service).CreateActivities(null!);

        Rejected(result.Result, "Activity data is required");
        service.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HeartRateBulk_OverTheCap_IsRejected()
    {
        var service = new Mock<IHeartRateService>();

        var result = await HeartRates(service).CreateHeartRates(Fill(1001, () => new UpsertHeartRateRequest { Bpm = 70 }));

        Rejected(result.Result, "Bulk operations are limited to 1000 heart rate records per request");
        service.Verify(
            s => s.CreateHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HeartRateBulk_NullPayload_IsRejected()
    {
        var service = new Mock<IHeartRateService>();

        var result = await HeartRates(service).CreateHeartRates(null!);

        Rejected(result.Result, "Heart rate data is required");
        service.Verify(
            s => s.CreateHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task StepCountBulk_OverTheCap_IsRejected()
    {
        var service = new Mock<IStepCountService>();

        var result = await StepCounts(service).CreateStepCounts(Fill(1001, () => new UpsertStepCountRequest { Metric = 100 }));

        Rejected(result.Result, "Bulk operations are limited to 1000 step count records per request");
        service.Verify(
            s => s.CreateStepCountsAsync(It.IsAny<IEnumerable<StepCount>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task StepCountBulk_NullPayload_IsRejected()
    {
        var service = new Mock<IStepCountService>();

        var result = await StepCounts(service).CreateStepCounts(null!);

        Rejected(result.Result, "Step count data is required");
        service.Verify(
            s => s.CreateStepCountsAsync(It.IsAny<IEnumerable<StepCount>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BodyWeightBatch_OverTheCap_IsRejected()
    {
        var service = new Mock<IBodyWeightService>();

        var result = await BodyWeights(service).CreateBodyWeights(Fill(1001, () => new BodyWeight { WeightKg = 70 }));

        Rejected(result.Result, "Bulk operations are limited to 1000 body weight records per request");
        service.Verify(
            s => s.CreateBodyWeightsAsync(It.IsAny<IEnumerable<BodyWeight>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BodyWeightBatch_EmptyPayload_IsRejected()
    {
        var service = new Mock<IBodyWeightService>();

        var result = await BodyWeights(service).CreateBodyWeights([]);

        Rejected(result.Result, "Body weight data is required");
        service.Verify(
            s => s.CreateBodyWeightsAsync(It.IsAny<IEnumerable<BodyWeight>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SleepBulk_OverItsOwnLowerCap_IsRejected()
    {
        var service = new Mock<ISleepService>();

        var result = await Sleep(service).CreateSessionsBulk(Fill(101, () => new SleepSession()));

        Rejected(result.Result, "Bulk operations are limited to 100 sessions per request");
        service.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SleepBulk_RejectsASessionWithASourceAppLongerThanItsColumn()
    {
        var start = T0.UtcDateTime;
        var service = new Mock<ISleepService>();

        var result = await RegisteredValidators.On(Sleep(service)).CreateSessionsBulk(
        [
            new SleepSession { StartTime = start, EndTime = start.AddHours(8), SourceApp = "health-connect" },
            new SleepSession { StartTime = start, EndTime = start.AddHours(8), SourceApp = new string('a', 201) },
        ]);

        Rejected(result.Result, "Sleep session at index 1 is invalid: SourceApp: The length of 'Source App' must be 200 characters or fewer. You entered 201 characters.");
        service.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SleepBulk_NamesTheSessionThatEndsBeforeItStarts_AndSavesNone()
    {
        var start = T0.UtcDateTime;
        var service = new Mock<ISleepService>();

        var result = await RegisteredValidators.On(Sleep(service)).CreateSessionsBulk(
        [
            new SleepSession { StartTime = start, EndTime = start.AddHours(8) },
            new SleepSession { StartTime = start, EndTime = start.AddHours(-1) },
        ]);

        Rejected(result.Result, "Sleep session at index 1 is invalid: EndTime: EndTime must not be before StartTime");
        service.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SleepBulk_LeavesOutASessionTheUserDeleted()
    {
        var deleted = new SleepSession { OriginalId = "sleep-deleted" };
        var fresh = new SleepSession { OriginalId = "sleep-fresh" };
        var service = new Mock<ISleepService>();
        service.Setup(s => s.UpsertSessionAsync(deleted, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException("sleep session", "original id 'sleep-deleted'"));
        service.Setup(s => s.UpsertSessionAsync(fresh, It.IsAny<CancellationToken>()))
            .ReturnsAsync(fresh);

        var result = await Sleep(service).CreateSessionsBulk([deleted, fresh]);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeEquivalentTo(new[] { fresh });
    }

    // ── The per-item validators auto-validation cannot reach ────────

    [Fact]
    public async Task SensorGlucoseBulk_RejectsAReadingOutsideTheMgdlRange()
    {
        var repo = new Mock<ISensorGlucoseRepository>();

        var result = await RegisteredValidators.On(SensorGlucose(repo)).CreateBulk(
            [new UpsertSensorGlucoseRequest { Timestamp = T0, Mgdl = -1 }]);

        Rejected(result.Result, "Sensor glucose at index 0 is invalid: Mgdl: Mgdl must be between 0 and 10000");
        repo.Verify(
            r => r.BulkCreateAsync(It.IsAny<IEnumerable<Core.Models.V4.SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SensorGlucoseBulk_NamesTheIndexOfTheOffendingReading()
    {
        var result = await RegisteredValidators.On(SensorGlucose()).CreateBulk(
        [
            new UpsertSensorGlucoseRequest { Timestamp = T0, Mgdl = 120 },
            new UpsertSensorGlucoseRequest { Timestamp = T0.AddMinutes(5), Mgdl = 115 },
            new UpsertSensorGlucoseRequest { Timestamp = T0.AddMinutes(10), Mgdl = 1_000_000 },
        ]);

        Rejected(result.Result, "Sensor glucose at index 2 is invalid: Mgdl: Mgdl must be between 0 and 10000");
    }

    [Fact]
    public async Task SensorGlucoseBulk_AcceptsReadingsEveryRulePasses()
    {
        var repo = new Mock<ISensorGlucoseRepository>();
        repo.Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<Core.Models.V4.SensorGlucose>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Core.Models.V4.SensorGlucose> models, WriteOrigin _, CancellationToken _) => [.. models]);

        var result = await RegisteredValidators.On(SensorGlucose(repo)).CreateBulk(
        [
            new UpsertSensorGlucoseRequest
            {
                Timestamp = T0,
                Mgdl = 120,
                Direction = GlucoseDirection.Flat,
                Device = "dexcom-g7",
                App = "xdrip",
                DataSource = "xdrip",
                GlucoseProcessing = "Smoothed",
            },
            new UpsertSensorGlucoseRequest { Timestamp = T0.AddMinutes(5), Mgdl = 0 },
        ]);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
    }

    [Fact]
    public async Task ApsSnapshotBulk_RejectsADataSourceLongerThanItsColumn()
    {
        var requests = Snapshots(2);
        requests[1].DataSource = new string('a', 257);

        var result = await RegisteredValidators.On(ApsController()).CreateApsSnapshots(requests);

        Rejected(result.Result, "APS snapshot at index 1 is invalid: DataSource: The length of 'Data Source' must be 256 characters or fewer. You entered 257 characters.");
        NothingPersisted();
    }

    [Fact]
    public async Task HeartRateBulk_RejectsAnItemTheValidatorRefuses()
    {
        var service = new Mock<IHeartRateService>();

        var result = await RegisteredValidators.On(HeartRates(service)).CreateHeartRates(
            [new UpsertHeartRateRequest { Timestamp = T0, Bpm = 70, SyncIdentifier = new string('a', 257) }]);

        Rejected(result.Result, "Heart rate at index 0 is invalid: SyncIdentifier: The length of 'Sync Identifier' must be 256 characters or fewer. You entered 257 characters.");
        service.Verify(
            s => s.CreateHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task StepCountBulk_RejectsAnItemTheValidatorRefuses()
    {
        var service = new Mock<IStepCountService>();

        var result = await RegisteredValidators.On(StepCounts(service)).CreateStepCounts(
            [new UpsertStepCountRequest { Timestamp = T0, Metric = 100, DataSource = new string('a', 257) }]);

        Rejected(result.Result, "Step count at index 0 is invalid: DataSource: The length of 'Data Source' must be 256 characters or fewer. You entered 257 characters.");
        service.Verify(
            s => s.CreateStepCountsAsync(It.IsAny<IEnumerable<StepCount>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BodyWeightBatch_RejectsAnItemTheValidatorRefuses()
    {
        var service = new Mock<IBodyWeightService>();

        var result = await RegisteredValidators.On(BodyWeights(service)).CreateBodyWeights(
            [new BodyWeight { WeightKg = 70, SyncIdentifier = new string('a', 257) }]);

        Rejected(result.Result, "Body weight at index 0 is invalid: SyncIdentifier: The length of 'Sync Identifier' must be 256 characters or fewer. You entered 257 characters.");
        service.Verify(
            s => s.CreateBodyWeightsAsync(It.IsAny<IEnumerable<BodyWeight>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ActivityBulk_RejectsAnItemTheValidatorRefuses()
    {
        var service = new Mock<IActivityService>();

        var result = await RegisteredValidators.On(Activities(service)).CreateActivities(
            [new UpsertActivityRequest { Type = new string('a', 101) }]);

        Rejected(result.Result, "Activity at index 0 is invalid: Type: The length of 'Type' must be 100 characters or fewer. You entered 101 characters.");
        service.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Controllers ─────────────────────────────────────────────────

    private static TRequest[] Fill<TRequest>(int count, Func<TRequest> item) =>
        [.. Enumerable.Range(0, count).Select(_ => item())];

    private static PumpSnapshotController PumpController() =>
        WithContext(new PumpSnapshotController(Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IPumpModeFolder>()));

    private static UploaderSnapshotController UploaderController() =>
        WithContext(new UploaderSnapshotController(Mock.Of<IUploaderSnapshotRepository>()));

    private static ActivityController Activities(Mock<IActivityService> service) =>
        WithContext(new ActivityController(service.Object, Mock.Of<IActivityDecomposer>()));

    private static HeartRateController HeartRates(Mock<IHeartRateService> service) =>
        WithContext(new HeartRateController(service.Object));

    private static StepCountController StepCounts(Mock<IStepCountService> service) =>
        WithContext(new StepCountController(service.Object));

    private static BodyWeightController BodyWeights(Mock<IBodyWeightService> service) =>
        WithContext(new BodyWeightController(service.Object));

    private static SleepController Sleep(Mock<ISleepService> service) =>
        WithContext(new SleepController(service.Object));

    private static SensorGlucoseController SensorGlucose(Mock<ISensorGlucoseRepository>? repo = null) =>
        WithContext(new SensorGlucoseController(
            (repo ?? new Mock<ISensorGlucoseRepository>()).Object,
            Mock.Of<IGlucoseProcessingResolver>(),
            Mock.Of<IPatientDeviceRepository>(),
            Mock.Of<IPatientDeviceStamper>(),
            TimeProvider.System));
}
