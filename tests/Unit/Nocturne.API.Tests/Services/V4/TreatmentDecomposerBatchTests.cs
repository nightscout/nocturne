using Nocturne.API.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories.V4;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

public class TreatmentDecomposerBatchTests : IDisposable
{
    private readonly NocturneDbContext _context;
    private readonly Mock<IBolusRepository> _bolusRepoMock;
    private readonly Mock<ICarbIntakeRepository> _carbRepoMock;
    private readonly Mock<IBGCheckRepository> _bgCheckRepoMock;
    private readonly Mock<INoteRepository> _noteRepoMock;
    private readonly Mock<IBolusCalculationRepository> _bolusCalcRepoMock;
    private readonly Mock<IDeviceEventRepository> _deviceEventRepoMock;
    private readonly Mock<ITempBasalRepository> _tempBasalRepoMock;
    private readonly Mock<IStateSpanService> _stateSpanServiceMock;
    private readonly Mock<ITreatmentFoodService> _treatmentFoodServiceMock;
    private readonly Mock<IDeviceService> _deviceServiceMock;
    private readonly Mock<IActiveProfileResolver> _activeProfileResolverMock;
    private readonly Mock<IPatientInsulinRepository> _insulinRepoMock;
    private readonly Mock<IBasalRateResolver> _basalRateResolverMock = new Mock<IBasalRateResolver>().AnswersBasalRates(_ => null);
    private readonly TreatmentDecomposer _decomposer;
    private readonly SentRecordingKeys _keys;

    public TreatmentDecomposerBatchTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        _keys = new SentRecordingKeys(new DecomposedTreatmentKeys(_context.AsFactory(), TimeProvider.System));

        _bolusRepoMock = new Mock<IBolusRepository>();
        _carbRepoMock = new Mock<ICarbIntakeRepository>();
        _carbRepoMock
            .Setup(x => x.GetReplacedFoodLogsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ReplacedFoodLog>());
        _bgCheckRepoMock = new Mock<IBGCheckRepository>();
        _noteRepoMock = new Mock<INoteRepository>();
        _bolusCalcRepoMock = new Mock<IBolusCalculationRepository>();
        _deviceEventRepoMock = new Mock<IDeviceEventRepository>();
        _tempBasalRepoMock = new Mock<ITempBasalRepository>().AnswersBatchFormsPerRecord();
        _stateSpanServiceMock = new Mock<IStateSpanService>().AnswersBatchFormsPerSpan();
        _treatmentFoodServiceMock = new Mock<ITreatmentFoodService>();
        _deviceServiceMock = new Mock<IDeviceService>().AnswersBatchFormsPerRecord();
        _activeProfileResolverMock = new Mock<IActiveProfileResolver>().AnswersInsulinContexts(_ => null);
        _insulinRepoMock = new Mock<IPatientInsulinRepository>();

        NothingHeld<IBolusRepository, V4Models.Bolus>(_bolusRepoMock);
        NothingHeld<ICarbIntakeRepository, V4Models.CarbIntake>(_carbRepoMock);
        NothingHeld<IBGCheckRepository, V4Models.BGCheck>(_bgCheckRepoMock);
        NothingHeld<INoteRepository, V4Models.Note>(_noteRepoMock);
        NothingHeld<IBolusCalculationRepository, V4Models.BolusCalculation>(_bolusCalcRepoMock);
        NothingHeld<IDeviceEventRepository, V4Models.DeviceEvent>(_deviceEventRepoMock);
        NothingHeld<ITempBasalRepository, V4Models.TempBasal>(_tempBasalRepoMock);

        // BulkUpsertAsync returns the input records
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _carbRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.CarbIntake>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.CarbIntake> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _bgCheckRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.BGCheck>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.BGCheck> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _noteRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Note>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.Note> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _bolusCalcRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.BolusCalculation>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.BolusCalculation> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _deviceEventRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.DeviceEvent> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _tempBasalRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.TempBasal> records, WriteOrigin origin, CancellationToken _) => [.. records]);
        _tempBasalRepoMock
            .Setup(x => x.GetByLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // StateSpanService returns a new StateSpan
        _stateSpanServiceMock
            .Setup(x => x.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) => span);

        // UpdateAsync returns the input bolus (for linking pass)
        _bolusRepoMock
            .Setup(x => x.UpdateAsync(It.IsAny<Guid>(), It.IsAny<V4Models.Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, V4Models.Bolus b, WriteOrigin origin, CancellationToken _) => b);

        // DeviceService returns null by default
        _deviceServiceMock
            .Setup(s => s.ResolveAsync(It.IsAny<V4Models.DeviceCategory>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)null);

        _decomposer = CreateDecomposer(_deviceServiceMock.Object);
    }

    private TreatmentDecomposer CreateDecomposer(IDeviceService deviceService)
    {
        return TreatmentDecomposerDoubles.Build(
            _context.AsFactory(), _keys,
            bolus: _bolusRepoMock.Object,
            tempBasal: _tempBasalRepoMock.Object,
            carbIntake: _carbRepoMock.Object,
            bgCheck: _bgCheckRepoMock.Object,
            note: _noteRepoMock.Object,
            deviceEvent: _deviceEventRepoMock.Object,
            bolusCalculation: _bolusCalcRepoMock.Object,
            stateSpans: _stateSpanServiceMock.Object,
            foods: _treatmentFoodServiceMock.Object,
            devices: deviceService,
            activeProfiles: _activeProfileResolverMock.Object,
            insulin: _insulinRepoMock.Object,
            relativeTempBasalRates: TempBasalTestDeps.Rates(_basalRateResolverMock.Object));
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DecomposeBatchAsync_ClassifiesAndBulkInserts()
    {
        // Arrange — batch with a bolus, carb correction, note, and bg check
        var treatments = new List<Treatment>
        {
            new() { Id = "bolus-1", EventType = "Correction Bolus", Mills = 1700000000000, Insulin = 2.5 },
            new() { Id = "carb-1", EventType = "Carb Correction", Mills = 1700000001000, Carbs = 15 },
            new() { Id = "note-1", EventType = "Note", Mills = 1700000002000, Notes = "Felt low" },
            new() { Id = "bg-1", EventType = "BG Check", Mills = 1700000003000, Glucose = 95, GlucoseType = "Finger" },
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        // Assert — correct partition sizes
        _bolusRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.Bolus>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _carbRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.CarbIntake>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _noteRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.Note>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _bgCheckRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.BGCheck>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // No bolus calc, device event, or temp basal calls
        _bolusCalcRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.BolusCalculation>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _deviceEventRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _tempBasalRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        result.CreatedRecords.Should().HaveCount(4);
        result.CorrelationId.Should().NotBeNull();
    }

    [Fact]
    public async Task DecomposeBatchAsync_EmptyBatch_NoRepositoryCalls()
    {
        // Act
        var result = await _decomposer.DecomposeBatchAsync([], WriteOrigin.Live);

        // Assert
        _bolusRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _carbRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.CarbIntake>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _bgCheckRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.BGCheck>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _noteRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Note>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _bolusCalcRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.BolusCalculation>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _deviceEventRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _tempBasalRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        result.CreatedRecords.Should().BeEmpty();
        result.CorrelationId.Should().BeNull();
    }

    /// <summary>
    /// Each temp resolves against the schedule in force at its own start, as the single path does, so
    /// a batch spanning a profile edit gives each side its own rate.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_PercentTempBasals_ResolveEachAtItsOwnStart()
    {
        _basalRateResolverMock.AnswersBasalRates(mills => mills < 1700001000000 ? 0.8 : 1.2);

        var treatments = new List<Treatment>
        {
            new() { Id = "tb-percent-1", EventType = "Temp Basal", Mills = 1700000000000, Duration = 30, Percent = -50 },
            new() { Id = "tb-percent-2", EventType = "Temp Basal", Mills = 1700002000000, Duration = 30, Percent = 50 },
            new() { Id = "tb-aaps", EventType = "Temp Basal", Mills = 1700003000000, Duration = 30, Percent = -30, Rate = 0.7 },
            new() { Id = "tb-absolute", EventType = "Temp Basal", Mills = 1700004000000, Duration = 30, Absolute = 1.5 },
        };

        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        var temps = result.CreatedRecords.OfType<V4Models.TempBasal>().ToDictionary(t => t.LegacyId!);
        temps["tb-percent-1"].Rate.Should().BeApproximately(0.4, 1e-9);
        temps["tb-percent-1"].ScheduledRate.Should().Be(0.8);
        temps["tb-percent-1"].Percent.Should().Be(-50);
        temps["tb-percent-2"].Rate.Should().BeApproximately(1.8, 1e-9);
        temps["tb-percent-2"].ScheduledRate.Should().Be(1.2);
        temps["tb-aaps"].Rate.Should().Be(0.7);
        temps["tb-aaps"].Percent.Should().Be(-30);
        temps["tb-absolute"].Rate.Should().Be(1.5);
        temps["tb-absolute"].Percent.Should().BeNull();
        temps["tb-absolute"].ScheduledRate.Should().BeNull();
    }

    /// <summary>
    /// AAPS uploads a temp ahead of the profile switch that set it; a percent-only temp resolves after
    /// the batch's switches are written, and a temp carrying its rate keeps it.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_PercentTempBeforeSwitchInTheSameBatch_SeesTheSwitch()
    {
        _basalRateResolverMock.AnswersBasalRates(_ => _context.ProfileActivations.Any() ? 1.5 : 1.0);

        var treatments = new List<Treatment>
        {
            new() { Id = "tb-percent", EventType = "Temp Basal", Mills = 1700000060000, Duration = 30, Percent = -50 },
            new() { Id = "tb-aaps", EventType = "Temp Basal", Mills = 1700000120000, Duration = 30, Percent = 50, Rate = 1.65 },
            new() { Id = "ps-1", EventType = "Profile Switch", Mills = 1700000000000, Profile = "Default", Duration = 0, Percentage = 150 },
        };

        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        var temps = result.CreatedRecords.OfType<V4Models.TempBasal>().ToDictionary(t => t.LegacyId!);
        temps["tb-percent"].Rate.Should().BeApproximately(0.75, 1e-9);
        temps["tb-aaps"].Rate.Should().Be(1.65);
    }

    [Fact]
    public async Task DecomposeBatchAsync_PercentOnlyTempWithNoScheduleInForce_LeavesRateUnknown()
    {
        var treatments = new List<Treatment>
        {
            new() { Id = "tb-percent", EventType = "Temp Basal", Mills = 1700000000000, Duration = 30, Percent = -50 },
        };

        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        var temp = result.CreatedRecords.OfType<V4Models.TempBasal>().Single();
        temp.Rate.Should().BeNull();
        temp.ScheduledRate.Should().BeNull();
        temp.Percent.Should().Be(-50);
    }

    [Fact]
    public async Task DecomposeBatchAsync_StateSpanTreatments_UsesTempBasalBulkAndIndividualUpsert()
    {
        // Arrange — temp basal (bulk-insertable) + temporary target (individual upsert)
        var treatments = new List<Treatment>
        {
            new() { Id = "tb-1", EventType = "Temp Basal", Mills = 1700000000000, Duration = 30, Absolute = 1.5 },
            new() { Id = "tt-1", EventType = "Temporary Target", Mills = 1700000001000, Duration = 60, TargetTop = 120, TargetBottom = 100 },
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        // Assert — temp basal uses bulk insert
        _tempBasalRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.TempBasal>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // Temporary target uses individual state span upsert
        _stateSpanServiceMock.Verify(
            x => x.UpsertStateSpanAsync(
                It.Is<StateSpan>(s => s.Category == StateSpanCategory.TemporaryTarget),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);

        result.CreatedRecords.Should().HaveCount(2);
    }

    [Fact]
    public async Task DecomposeBatchAsync_LinksBolusToCalculation()
    {
        // Arrange — Bolus Wizard treatment that produces both bolus and calculation
        var treatments = new List<Treatment>
        {
            new()
            {
                Id = "bw-1",
                EventType = "Bolus Wizard",
                Mills = 1700000000000,
                Insulin = 3.0,
                Carbs = 30,
                BloodGlucoseInput = 150,
                CR = 10,
            },
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        // Assert — both bolus and calculation created
        _bolusRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.Bolus>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _bolusCalcRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.BolusCalculation>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // Carb intake also produced (insulin + carbs override rule)
        _carbRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.CarbIntake>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // The calculation id travels with the bolus's own upsert, so no second write links it.
        _bolusRepoMock.Verify(
            x => x.UpdateAsync(It.IsAny<Guid>(), It.IsAny<V4Models.Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Verify the bolus in CreatedRecords has a linked BolusCalculationId
        var bolus = result.CreatedRecords.OfType<V4Models.Bolus>().Single();
        var calc = result.CreatedRecords.OfType<V4Models.BolusCalculation>().Single();
        bolus.BolusCalculationId.Should().Be(calc.Id);
    }

    [Fact]
    public async Task DecomposeBatchAsync_GivesEachTreatmentItsOwnCorrelationId()
    {
        var treatments = new List<Treatment>
        {
            new() { Id = "meal-1", EventType = "Meal Bolus", Mills = 1700000000000, Insulin = 5.0, Carbs = 45 },
            new() { Id = "meal-2", EventType = "Meal Bolus", Mills = 1700003600000, Insulin = 3.0, Carbs = 30 },
            new() { Id = "carbs-3", EventType = "Carb Correction", Mills = 1700007200000, Carbs = 15 },
        };

        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        var records = result.CreatedRecords.OfType<V4Models.IV4Record>().ToList();
        records.Should().HaveCount(5);
        records.Should().OnlyContain(r => r.CorrelationId.HasValue && r.CorrelationId != Guid.Empty);

        var idsByTreatment = records
            .GroupBy(r => r.LegacyId)
            .ToDictionary(g => g.Key!, g => g.Select(r => r.CorrelationId!.Value).Distinct().ToList());
        idsByTreatment.Should().HaveCount(3);
        idsByTreatment.Values.Should().OnlyContain(ids => ids.Count == 1, "a meal bolus's bolus and carb intake are siblings");
        idsByTreatment.Values.Select(ids => ids[0]).Should().OnlyHaveUniqueItems("treatments are separate source records");

        result.CorrelationId.Should().Be(idsByTreatment["meal-1"][0]);
    }

    [Fact]
    public async Task DecomposeBatchAsync_MealBolus_ProducesBothBolusAndCarbIntake()
    {
        // Arrange — Meal Bolus should produce both bolus + carb
        var treatments = new List<Treatment>
        {
            new() { Id = "meal-1", EventType = "Meal Bolus", Mills = 1700000000000, Insulin = 5.0, Carbs = 45 },
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        // Assert
        _bolusRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.Bolus>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        _carbRepoMock.Verify(
            x => x.BulkUpsertAsync(
                It.Is<IEnumerable<V4Models.CarbIntake>>(list => list.Count() == 1),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        result.CreatedRecords.Should().HaveCount(2);
    }

    /// <summary>
    /// A bulk-uploaded meal treatment's <c>foodType</c> is preserved as its carb intake's
    /// <see cref="TreatmentFood"/> line, as on the single-record path — the carb intake's id is
    /// only known once the bulk write has persisted it, so the line is written afterwards.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_MealWithFoodType_WritesTreatmentFoodLine()
    {
        // Arrange — the persisted carb intakes carry repository-assigned ids
        var mealCarbIntakeId = Guid.CreateVersion7();
        _carbRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.CarbIntake>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.CarbIntake> records, WriteOrigin _, CancellationToken _) =>
            {
                var persisted = records.ToList();
                foreach (var record in persisted)
                    record.Id = record.LegacyId == "meal-1" ? mealCarbIntakeId : Guid.CreateVersion7();
                return [.. persisted];
            });

        var treatments = new List<Treatment>
        {
            new() { Id = "meal-1", EventType = "Meal Bolus", Mills = 1700000000000, Insulin = 5.0, Carbs = 45, FoodType = "Sandwich" },
            new() { Id = "carb-1", EventType = "Carb Correction", Mills = 1700000001000, Carbs = 15 },
        };

        // Act
        await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        // Assert — one line, on the meal's carb intake, carrying the legacy food type
        _treatmentFoodServiceMock.Verify(
            x => x.AddFirstAsync(
                It.Is<IReadOnlyCollection<TreatmentFood>>(lines => lines.Count(f =>
                    f.CarbIntakeId == mealCarbIntakeId && f.Note == "Sandwich" && f.Carbs == 45m) == 1),
                It.IsAny<CancellationToken>()),
            Times.Once);

        // The carb correction names no food, so it gets no line
        _treatmentFoodServiceMock.Verify(
            x => x.AddFirstAsync(It.Is<IReadOnlyCollection<TreatmentFood>>(lines => lines.Count == 1), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A connector replaying its catch-up overlap window re-sends a carb intake the bulk write
    /// upserts in place on its sync key, which it reports as updated, so the food line must not be
    /// written a second time. Those rows are the user-editable food breakdown and feed the legacy
    /// projection, so a duplicate per replay compounds.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_SyncUpsertedCarbIntakeAlreadyHasFoodLine_WritesNoSecondLine()
    {
        // Arrange — the bulk write returns the stored row it upserted in place
        var storedCarbIntakeId = Guid.CreateVersion7();
        _carbRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.CarbIntake>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.CarbIntake> records, WriteOrigin _, CancellationToken _) =>
            {
                var upserted = records.ToList();
                foreach (var record in upserted)
                    record.Id = storedCarbIntakeId;
                return new BulkWrite<V4Models.CarbIntake>(upserted, 0) { Updated = upserted };
            });

        var treatments = new List<Treatment>
        {
            new()
            {
                Id = "meal-1",
                EventType = "Meal Bolus",
                Mills = 1700000000000,
                Insulin = 5.0,
                Carbs = 45,
                FoodType = "Sandwich",
                SyncIdentifier = "sync-1",
                DataSource = "dexcom-connector",
            },
        };

        // Act
        await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        // Assert
        _treatmentFoodServiceMock.Verify(
            x => x.AddFirstAsync(It.IsAny<IReadOnlyCollection<TreatmentFood>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The bulk write keeps the last record of a legacy id repeated in the batch, so the food line
    /// must describe that same last treatment rather than an earlier duplicate's food type.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_DuplicateLegacyId_FoodLineFollowsTheInsertedTreatment()
    {
        // Arrange — emulate the bulk write's keep-last dedup by legacy id
        var carbIntakeId = Guid.CreateVersion7();
        _carbRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.CarbIntake>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<V4Models.CarbIntake> records, WriteOrigin _, CancellationToken _) =>
            {
                var inserted = records.GroupBy(r => r.LegacyId!).Select(g => g.Last()).ToList();
                foreach (var record in inserted)
                    record.Id = carbIntakeId;
                return [.. inserted];
            });

        var treatments = new List<Treatment>
        {
            new() { Id = "dupe-1", EventType = "Carb Correction", Mills = 1700000000000, Carbs = 45, FoodType = "Sandwich" },
            new() { Id = "dupe-1", EventType = "Carb Correction", Mills = 1700000000000, Carbs = 45, FoodType = "Pizza" },
        };

        // Act
        await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        // Assert
        _treatmentFoodServiceMock.Verify(
            x => x.AddFirstAsync(
                It.Is<IReadOnlyCollection<TreatmentFood>>(lines => lines.Count(f => f.CarbIntakeId == carbIntakeId && f.Note == "Pizza") == 1),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _treatmentFoodServiceMock.Verify(
            x => x.AddFirstAsync(It.Is<IReadOnlyCollection<TreatmentFood>>(lines => lines.Count == 1), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DecomposeBatchAsync_ProfileSwitch_WritesAProfileActivation()
    {
        var treatments = new List<Treatment>
        {
            new() { Id = "ps-1", EventType = "Profile Switch", Mills = 1700000000000, Profile = "Default", Duration = 0 },
        };

        var result = await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        result.CreatedRecords.OfType<V4Models.ProfileActivation>().Should().ContainSingle()
            .Which.LegacyId.Should().Be("ps-1");
        _stateSpanServiceMock.Verify(
            x => x.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        _tempBasalRepoMock.Verify(
            x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        result.CreatedRecords.Should().HaveCount(1);
    }

    [Fact]
    public async Task DecomposeBatchAsync_OnePumpManyTreatments_WritesLastSeenOnceWithTheNewestTimestamp()
    {
        var pumpId = Guid.NewGuid();
        var deviceRepo = new Mock<IDeviceRepository>();
        deviceRepo
            .Setup(r => r.FindByIdentitiesAsync(DeviceRepositoryMatchers.Naming(V4Models.DeviceCategory.InsulinPump, "Omnipod DASH", "SN-1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceRepositoryMatchers.Found(new V4Models.Device
            {
                Id = pumpId,
                Category = V4Models.DeviceCategory.InsulinPump,
                Type = "Omnipod DASH",
                Serial = "SN-1",
                FirstSeenTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_000).UtcDateTime,
                LastSeenTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_000).UtcDateTime,
            }));
        var decomposer = CreateDecomposer(CreateDeviceService(deviceRepo));

        var treatments = Enumerable.Range(1, 5)
            .Select(n => new Treatment
            {
                Id = $"bolus-{n}",
                EventType = "Correction Bolus",
                Mills = 1_000 + n * 1_000,
                Insulin = 1,
                PumpType = "Omnipod DASH",
                PumpSerial = "SN-1",
            })
            .ToList();

        await decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        deviceRepo.Verify(
            r => r.WidenSeenWindowAsync(
                pumpId, DateTimeOffset.FromUnixTimeMilliseconds(6_000).UtcDateTime,
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        deviceRepo.Verify(
            r => r.WidenSeenWindowAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DecomposeBatchAsync_BatchThrowsAndLastSeenWriteWouldFail_SurfacesTheBatchException()
    {
        var deviceRepo = new Mock<IDeviceRepository>();
        deviceRepo
            .Setup(r => r.FindByIdentitiesAsync(DeviceRepositoryMatchers.Naming(V4Models.DeviceCategory.InsulinPump, "Omnipod DASH", "SN-1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceRepositoryMatchers.Found(new V4Models.Device
            {
                Id = Guid.NewGuid(),
                Category = V4Models.DeviceCategory.InsulinPump,
                Type = "Omnipod DASH",
                Serial = "SN-1",
                FirstSeenTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_000).UtcDateTime,
                LastSeenTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_000).UtcDateTime,
            }));
        deviceRepo
            .Setup(r => r.FindByIdentitiesAsync(DeviceRepositoryMatchers.Naming(V4Models.DeviceCategory.InsulinPump, "Omnipod DASH", "SN-2"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("batch failure"));
        deviceRepo
            .Setup(r => r.WidenSeenWindowAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("flush failure"));
        var decomposer = CreateDecomposer(CreateDeviceService(deviceRepo));

        var treatments = new List<Treatment>
        {
            new() { Id = "bolus-1", EventType = "Correction Bolus", Mills = 2_000, Insulin = 1, PumpType = "Omnipod DASH", PumpSerial = "SN-1" },
            new() { Id = "bolus-2", EventType = "Correction Bolus", Mills = 3_000, Insulin = 1, PumpType = "Omnipod DASH", PumpSerial = "SN-2" },
        };

        var act = () => decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Live);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("batch failure");
    }

    private async Task<List<V4Models.TempBasal>> BatchPutStoredTempBasalAsync(
        V4Models.TempBasal stored, V4Models.TempBasalOrigin echoedOrigin, V4Models.TempBasalOriginEvidence echoedEvidence)
    {
        var put = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(stored);
        put.AdditionalProperties!["basalOrigin"] = echoedOrigin.ToString();
        put.AdditionalProperties["originEvidence"] = echoedEvidence.ToString();
        put = System.Text.Json.JsonSerializer.Deserialize<Treatment>(System.Text.Json.JsonSerializer.Serialize(put))!;
        put.Id = stored.LegacyId;
        _tempBasalRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);
        List<V4Models.TempBasal> written = [];
        _tempBasalRepoMock
            .Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<V4Models.TempBasal> tbs, WriteOrigin _, CancellationToken _) => written = [.. tbs])
            .ReturnsAsync((IEnumerable<V4Models.TempBasal> tbs, WriteOrigin _, CancellationToken _) => [.. tbs]);

        await _decomposer.DecomposeBatchAsync([put], WriteOrigin.Live);
        return written;
    }

    private static V4Models.TempBasal StoredTempBasal(
        V4Models.TempBasalOrigin origin, V4Models.TempBasalOriginEvidence evidence) => new()
    {
        Id = Guid.CreateVersion7(),
        LegacyId = "tb-batch-origin",
        StartTimestamp = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc),
        EndTimestamp = new DateTime(2026, 9, 20, 12, 30, 0, DateTimeKind.Utc),
        Rate = 0.4,
        Origin = origin,
        OriginEvidence = evidence,
        App = "Trio",
    };

    [Theory]
    [InlineData(V4Models.TempBasalOriginEvidence.Snapshot)]
    [InlineData(V4Models.TempBasalOriginEvidence.Uploader)]
    public async Task DecomposeBatchAsync_ChangingTheOriginWhileEchoingEvidence_StatesTheNewOrigin(
        V4Models.TempBasalOriginEvidence echoed)
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, echoed);

        var written = await BatchPutStoredTempBasalAsync(stored, V4Models.TempBasalOrigin.Manual, echoed);

        var tempBasal = written.Should().ContainSingle().Subject;
        tempBasal.Origin.Should().Be(V4Models.TempBasalOrigin.Manual);
        tempBasal.OriginEvidence.Should().Be(V4Models.TempBasalOriginEvidence.Reported);
    }

    [Theory]
    [InlineData(V4Models.TempBasalOriginEvidence.Snapshot)]
    [InlineData(V4Models.TempBasalOriginEvidence.Uploader)]
    public async Task DecomposeBatchAsync_EchoingTheStoredOrigin_KeepsItAndItsEvidence(
        V4Models.TempBasalOriginEvidence echoed)
    {
        var stored = StoredTempBasal(V4Models.TempBasalOrigin.Algorithm, echoed);

        var written = await BatchPutStoredTempBasalAsync(stored, V4Models.TempBasalOrigin.Algorithm, echoed);

        var tempBasal = written.Should().ContainSingle().Subject;
        tempBasal.Origin.Should().Be(V4Models.TempBasalOrigin.Algorithm);
        tempBasal.OriginEvidence.Should().Be(echoed);
    }

    /// <summary>
    /// Once the bolus of a wizard is refused, nothing more of the wizard is written; the other
    /// treatment the bolus table held is written by the rerun.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_ARefusedBolus_WritesNothingMoreOfItsTreatment()
    {
        RefuseWhere<V4Models.Bolus>(_bolusRepoMock, b => b.LegacyId == "wizard");
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = "wizard", EventType = "Bolus Wizard", Insulin = 4, Carbs = 40, FoodType = "toast", Mills = 1_790_000_000_000 },
            new Treatment { Id = "other", EventType = "Meal Bolus", Insulin = 2, Carbs = 20, Mills = 1_790_000_300_000 },
        ], WriteOrigin.Live, default, decomposition);

        decomposition.Rejected.Keys.Should().Equal(0);
        decomposition.StoredRecords.OfType<V4Models.CarbIntake>().Select(c => c.LegacyId).Should().Equal("other");
        decomposition.StoredRecords.OfType<V4Models.Bolus>().Select(b => b.LegacyId).Should().Equal("other");
        _treatmentFoodServiceMock.Verify(
            s => s.AddFirstAsync(It.IsAny<IReadOnlyCollection<TreatmentFood>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DecomposeBatchAsync_ARefusedPumpSuspend_OpensNoSuspension()
    {
        RefuseWhere<V4Models.DeviceEvent>(_deviceEventRepoMock, e => e.LegacyId == "suspend");
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = "suspend", EventType = "Pump Suspend", Mills = 1_790_000_000_000 },
            new Treatment { Id = "site", EventType = "Site Change", Mills = 1_790_000_300_000 },
        ], WriteOrigin.Live, default, decomposition);

        decomposition.Rejected.Keys.Should().Equal(0);
        decomposition.StoredRecords.OfType<V4Models.DeviceEvent>().Select(e => e.LegacyId).Should().Equal("site");
        _stateSpanServiceMock.Verify(
            s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A meal's bolus and its carbs sent under a legacy id of their own share a group; refusing the
    /// bolus rejects the bolus's treatment, not the last of its group.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_ARefusedMealBolus_RejectsItsOwnTreatmentAndNotItsSeparatelyKeyedCarbs()
    {
        var group = Guid.CreateVersion7();
        _bolusRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.Bolus { Id = Guid.CreateVersion7(), LegacyId = "meal-insulin", CorrelationId = group, Insulin = 3 }]);
        _carbRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.CarbIntake { Id = Guid.CreateVersion7(), LegacyId = "meal-carbs", CorrelationId = group, Carbs = 30 }]);
        RefuseWhere<V4Models.Bolus>(_bolusRepoMock, b => b.LegacyId == "meal-insulin");
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = "meal-insulin", EventType = "Meal Bolus", Insulin = 3, Mills = 1_790_000_000_000 },
            new Treatment { Id = "meal-carbs", EventType = "Meal Bolus", Carbs = 30, Mills = 1_790_000_000_000 },
        ], WriteOrigin.Live, default, decomposition);

        decomposition.Groups.Should().Equal(group, group);
        decomposition.Rejected.Keys.Should().Equal(0);
        decomposition.StoredRecords.OfType<V4Models.CarbIntake>().Select(c => c.LegacyId).Should().Equal("meal-carbs");
    }

    /// <summary>
    /// Carbs re-sent under a legacy id whose group holds no bolus under it are not the meal's half, so they are
    /// stored under their own id rather than onto the group's carbs.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_CarbsResentUnderANoteWhoseGroupHoldsOtherCarbs_KeepTheirOwnId()
    {
        var group = Guid.CreateVersion7();
        _noteRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.Note { Id = Guid.CreateVersion7(), LegacyId = "note-then-carbs", CorrelationId = group, Text = "a note" }]);
        _carbRepoMock
            .Setup(r => r.GetGroupCarbsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StoredCarbIntake(
                new V4Models.CarbIntake { Id = Guid.CreateVersion7(), LegacyId = "other-carbs", CorrelationId = group, Carbs = 40 },
                Hidden: false)]);
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = "note-then-carbs", EventType = "Carb Correction", Carbs = 25, Mills = 1_790_000_000_000 },
        ], WriteOrigin.Live, default, decomposition);

        decomposition.StoredRecords.OfType<V4Models.CarbIntake>().Select(c => c.LegacyId).Should().Equal("note-then-carbs");
    }

    /// <summary>
    /// A meal re-sent onto the carbs the caller's history clamp hides answers the half the repository wrote,
    /// under the writer's legacy id, among the updated records. The repository's <c>Hidden</c> flag drives that
    /// branch, not the clamp, so the run is unclamped.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_AMealResentOntoHiddenCarbs_AnswersTheWrittenHalfAsUpdated()
    {
        var group = Guid.CreateVersion7();
        var hidden = new V4Models.CarbIntake { Id = Guid.CreateVersion7(), LegacyId = "meal-carbs", CorrelationId = group, Carbs = 40 };
        _bolusRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.Bolus { Id = Guid.CreateVersion7(), LegacyId = "meal-insulin", CorrelationId = group, Insulin = 3 }]);
        _carbRepoMock
            .Setup(r => r.GetGroupCarbsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StoredCarbIntake(hidden, Hidden: true)]);
        _carbRepoMock
            .Setup(r => r.UpdateMealHalvesAsync(
                It.IsAny<IReadOnlyList<(Guid Id, V4Models.CarbIntake Sent)>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<(Guid Id, V4Models.CarbIntake Sent)> halves, WriteOrigin _, CancellationToken _) =>
            {
                var written = halves.Select(h => new V4Models.CarbIntake
                {
                    Id = h.Id,
                    LegacyId = h.Sent.LegacyId,
                    CorrelationId = group,
                    Carbs = h.Sent.Carbs,
                }).ToList();
                return new BulkWrite<V4Models.CarbIntake>(written, 0) { Updated = written };
            });
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = "meal-insulin", EventType = "Meal Bolus", Insulin = 3, Carbs = 45, Mills = 1_790_000_000_000 },
        ], WriteOrigin.Live, default, decomposition);

        decomposition.UpdatedRecords.OfType<V4Models.CarbIntake>()
            .Select(c => (c.Id, c.LegacyId, c.Carbs))
            .Should().Equal((hidden.Id, "meal-insulin", 45d));
    }

    public enum MealCarbsStored
    {
        /// <summary>Under an id of their own, before the window of the caller's clamp.</summary>
        Hidden,

        /// <summary>Under no legacy id, by the writer of the bolus.</summary>
        Unkeyed,

        UnkeyedOfAnotherWriter,
    }

    [Theory]
    [InlineData(MealCarbsStored.Hidden)]
    [InlineData(MealCarbsStored.Unkeyed)]
    [InlineData(MealCarbsStored.UnkeyedOfAnotherWriter)]
    public async Task DecomposeBatchAsync_AStoredMealsCarbsRefused_RejectsItsOwnTreatmentWhole(MealCarbsStored carbs)
    {
        var writes = StoredMeals(carbs, refusal: Refusal);
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(ResentMeals(), WriteOrigin.Live, default, decomposition);

        decomposition.Rejected.Keys.Should().Equal(1);
        decomposition.StoredRecords.OfType<V4Models.Bolus>().Select(b => b.LegacyId).Should().Equal("meal-0", "meal-2");
        decomposition.StoredRecords.OfType<V4Models.CarbIntake>().Select(c => c.CorrelationId)
            .Should().Equal(decomposition.StoredRecords.OfType<V4Models.Bolus>().Select(b => b.CorrelationId));
        decomposition.StoredRecords.OfType<V4Models.CarbIntake>().Select(c => c.LegacyId)
            .Should().Equal(carbs == MealCarbsStored.UnkeyedOfAnotherWriter ? [null, null] : ["meal-0", "meal-2"]);
        decomposition.Of(1).StoredRecords.Should().BeEmpty();
        string[] expected = carbs != MealCarbsStored.Unkeyed ? ["meal-0,meal-1,meal-2", "meal-0", "meal-1", "meal-2"] : ["meal-0", "meal-1", "meal-2"];
        writes.Should().Equal(expected);
    }

    [Theory]
    [InlineData(MealCarbsStored.Hidden)]
    [InlineData(MealCarbsStored.Unkeyed)]
    [InlineData(MealCarbsStored.UnkeyedOfAnotherWriter)]
    public async Task DecomposeBatchAsync_StoredMealsCarbsAccepted_AreWrittenWithNoFurtherWrite(MealCarbsStored carbs)
    {
        var writes = StoredMeals(carbs, refusal: null);
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(ResentMeals(), WriteOrigin.Live, default, decomposition);

        decomposition.Rejected.Should().BeEmpty();
        string[] expected = carbs != MealCarbsStored.Unkeyed ? ["meal-0,meal-1,meal-2"] : ["meal-0", "meal-1", "meal-2"];
        writes.Should().Equal(expected);
    }

    [Theory]
    [InlineData(MealCarbsStored.Hidden)]
    [InlineData(MealCarbsStored.Unkeyed)]
    [InlineData(MealCarbsStored.UnkeyedOfAnotherWriter)]
    public async Task DecomposeBatchAsync_AStoreFailureOnAStoredMealsCarbs_StopsTheBatch(MealCarbsStored carbs)
    {
        StoredMeals(carbs, refusal: () => new DbUpdateException(
            "deadlock", new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected)));
        var decomposition = new TreatmentDecomposition();

        var act = () => _decomposer.DecomposeBatchAsync(ResentMeals(), WriteOrigin.Live, default, decomposition);

        await act.Should().ThrowAsync<DbUpdateException>();
        decomposition.Rejected.Should().BeEmpty();
        decomposition.StoredRecords.OfType<V4Models.Bolus>().Should().BeEmpty();
    }

    private static List<Treatment> ResentMeals() =>
        [.. Enumerable.Range(0, 3).Select(i => new Treatment
        {
            Id = $"meal-{i}", EventType = "Meal Bolus", Insulin = 3, Carbs = 45, Mills = 1_790_000_000_000 + i * 3_600_000L,
        })];

    /// <summary>
    /// Stores <see cref="ResentMeals"/> with their carbs as <paramref name="carbs"/> says, and fails a
    /// write by row id of the carbs of <c>meal-1</c> with <paramref name="refusal"/> when it is given.
    /// </summary>
    /// <returns>The meals of each such write, as it is made.</returns>
    private List<string> StoredMeals(MealCarbsStored carbs, Func<DbUpdateException>? refusal)
    {
        var hidden = carbs == MealCarbsStored.Hidden;
        Guid? writer = carbs == MealCarbsStored.UnkeyedOfAnotherWriter ? Guid.CreateVersion7() : null;
        var groups = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).ToList();
        _bolusRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. groups.Select((group, i) => new V4Models.Bolus
            {
                Id = Guid.CreateVersion7(), LegacyId = $"meal-{i}", CorrelationId = group, Insulin = 3,
            })]);
        _carbRepoMock
            .Setup(r => r.GetGroupCarbsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. groups.Select((group, i) => new StoredCarbIntake(
                new V4Models.CarbIntake
                {
                    Id = Guid.CreateVersion7(), LegacyId = hidden ? $"carbs-{i}" : null, CorrelationId = group, Carbs = 40,
                },
                hidden, writer))]);
        _bolusRepoMock
            .Setup(r => r.GetGroupBolusesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. groups.Select((group, i) => new StoredGroupBolus(Guid.CreateVersion7(), group, $"meal-{i}", null, null))]);

        var writes = new List<string>();
        void Write(IEnumerable<V4Models.CarbIntake> meals)
        {
            var ids = meals.Select(m => $"meal-{groups.IndexOf(m.CorrelationId!.Value)}").ToList();
            writes.Add(string.Join(",", ids));
            if (refusal is not null && ids.Contains("meal-1"))
                throw refusal();
        }

        _carbRepoMock
            .Setup(r => r.UpdateMealHalvesAsync(
                It.IsAny<IReadOnlyList<(Guid Id, V4Models.CarbIntake Sent)>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<(Guid Id, V4Models.CarbIntake Sent)> halves, WriteOrigin _, CancellationToken _) =>
            {
                List<V4Models.CarbIntake> sent = [.. halves.Select(h => h.Sent)];
                Write(sent);
                return new BulkWrite<V4Models.CarbIntake>(sent, 0) { Updated = sent };
            });
        _carbRepoMock
            .Setup(r => r.UpdateAsync(
                It.IsAny<Guid>(), It.IsAny<V4Models.CarbIntake>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, V4Models.CarbIntake meal, WriteOrigin _, CancellationToken _) =>
            {
                Write([meal]);
                return meal;
            });
        return writes;
    }

    /// <summary>A re-sent treatment whose stored rows hold different correlation ids takes its bolus's.</summary>
    [Fact]
    public async Task DecomposeBatchAsync_AStoredGroupWhoseRowsHoldDifferentIds_GivesTheResendItsBolussId()
    {
        var bolusGroup = Guid.CreateVersion7();
        _bolusRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.Bolus { Id = Guid.CreateVersion7(), LegacyId = "meal-forked", CorrelationId = bolusGroup, Insulin = 3 }]);
        _carbRepoMock
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new V4Models.CarbIntake { Id = Guid.CreateVersion7(), LegacyId = "meal-forked", CorrelationId = Guid.CreateVersion7(), Carbs = 30 }]);
        var decomposition = new TreatmentDecomposition();

        await _decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = "meal-forked", EventType = "Meal Bolus", Insulin = 3, Carbs = 30, Mills = 1_790_000_000_000 },
        ], WriteOrigin.Live, default, decomposition);

        decomposition.Groups.Should().Equal(bolusGroup);
    }

    /// <summary>
    /// A span refused in the bulk write sends the spans one at a time; a failure that ends the batch
    /// part way through them keeps the spans written before it, so the batch stops at the treatment
    /// whose span failed.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_AFailureWhileWritingSpansOneAtATime_KeepsTheSpansWrittenBeforeIt()
    {
        _stateSpanServiceMock
            .Setup(s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StateSpan> spans, WriteOrigin _, CancellationToken _) => spans switch
            {
                [{ OriginalId: "target-1" } span] => (IReadOnlyList<StateSpanUpsert>)[new StateSpanUpsert(span, UpsertOutcome.Created)],
                [{ OriginalId: "target-2" }] => throw new TimeoutException(),
                _ => throw Refusal(),
            });
        var decomposition = new TreatmentDecomposition();

        var act = () => _decomposer.DecomposeBatchAsync(
            [.. Enumerable.Range(0, 3).Select(i => new Treatment
            {
                Id = $"target-{i}", EventType = "Temporary Target", Duration = 30, TargetTop = 120, TargetBottom = 100,
                Mills = 1_790_000_000_000 + i * 3_600_000L,
            })], WriteOrigin.Live, default, decomposition);

        await act.Should().ThrowAsync<TimeoutException>();
        decomposition.Rejected.Keys.Should().Equal(0);
        decomposition.Of(1).StoredRecords.OfType<StateSpan>().Select(s => s.OriginalId).Should().Equal("target-1");
        decomposition.Wrote.Should().Equal(false, true, false);
        decomposition.Of(2).StoredRecords.Should().BeEmpty();
        decomposition.StoresNothing(2).Should().BeFalse();
    }

    /// <summary>Makes <paramref name="repository"/> refuse, for its data, any write holding a record that matches <paramref name="refused"/>.</summary>
    private static void RefuseWhere<TRecord>(Mock repository, Func<TRecord, bool> refused)
        where TRecord : class =>
        repository.As<IBulkUpsertRepository<TRecord>>()
            .Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<TRecord>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<TRecord> records, WriteOrigin _, CancellationToken _) =>
                records.Any(refused) ? throw Refusal() : (BulkWrite<TRecord>)[.. records]);

    private static DbUpdateException Refusal() =>
        new("refused", new PostgresException("value too long for type character varying(255)", "ERROR", "ERROR", "22001"));

    private static DeviceService CreateDeviceService(Mock<IDeviceRepository> deviceRepo)
    {
        var patientDevices = new Mock<IPatientDeviceRepository>();
        patientDevices
            .Setup(r => r.GetByDeviceIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return new DeviceService(deviceRepo.Object, patientDevices.Object, SettableTenantAccessor.Resolved(), DeviceDateClockDoubles.Utc());
    }

    /// <summary>
    /// A v4-native treatment is written back under its record's uuid prefix; the pull-back must
    /// land on that record. The decomposer offers every treatment table the ids that can name a
    /// stored record, before the upserts, and gives the adopting record's correlation siblings the
    /// same id in every table (the carbs of a meal whose bolus took it).
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_AdoptsTheWireIdOnTheStoredTreatmentBeforeUpserting()
    {
        const string wireId = "0198c2a41f3b7c2d9e556a1b";
        var correlationId = Guid.CreateVersion7();
        var calls = new List<string>();
        _bolusRepoMock
            .Setup(x => x.FindUnkeyedOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UnkeyedOwnId(wireId, WriteBackMaySend: false)]);
        _bolusRepoMock
            .Setup(x => x.AdoptOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<string> ids, CancellationToken _) => calls.Add($"bolus.adopt({string.Join(",", ids)})"))
            .ReturnsAsync([new V4Models.Bolus { LegacyId = wireId, CorrelationId = correlationId }]);
        _carbRepoMock
            .Setup(x => x.AdoptLegacyIdsByCorrelationAsync(It.IsAny<IReadOnlyDictionary<Guid, string>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyDictionary<Guid, string> map, CancellationToken _) => calls.Add($"carb.siblings({map[correlationId]})"))
            .ReturnsAsync(1);
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("bolus.upsert"))
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);

        await _decomposer.DecomposeBatchAsync(
        [
            new Treatment { Id = wireId, EventType = "Meal Bolus", Mills = 1700000000000, Insulin = 2.5, Carbs = 40 },
            new Treatment { Id = "aaps-bolus-7", EventType = "Correction Bolus", Mills = 1700000300000, Insulin = 1 },
        ], WriteOrigin.Live);

        calls.Should().Equal($"bolus.adopt({wireId})", $"carb.siblings({wireId})", "bolus.upsert");
        VerifyOffered<ICarbIntakeRepository, V4Models.CarbIntake>(_carbRepoMock, wireId);
        VerifyOffered<IBGCheckRepository, V4Models.BGCheck>(_bgCheckRepoMock, wireId);
        VerifyOffered<INoteRepository, V4Models.Note>(_noteRepoMock, wireId);
        VerifyOffered<IBolusCalculationRepository, V4Models.BolusCalculation>(_bolusCalcRepoMock, wireId);
        VerifyOffered<IDeviceEventRepository, V4Models.DeviceEvent>(_deviceEventRepoMock, wireId);
        VerifyOffered<ITempBasalRepository, V4Models.TempBasal>(_tempBasalRepoMock, wireId);
    }

    private static void VerifyOffered<TRepo, TRecord>(Mock<TRepo> repo, string wireId)
        where TRepo : class, ILegacyKeyedRepository<TRecord>
        where TRecord : class, V4Models.IV4Record
        => repo.Verify(
            x => x.AdoptOwnIdsAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { wireId })), It.IsAny<CancellationToken>()),
            Times.Once);

    [Fact]
    public async Task DecomposeAsync_AdoptsTheCanonicalUuidOfAStoredTreatment_AndSkipsIdsThatNameNone()
    {
        const string uuid = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        _noteRepoMock
            .Setup(x => x.FindUnkeyedOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, string _, CancellationToken _) =>
                ids.Where(i => i == uuid).Select(i => new UnkeyedOwnId(i, WriteBackMaySend: false)));
        _noteRepoMock
            .Setup(x => x.AdoptOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                ids.Where(i => i == uuid).Select(i => new V4Models.Note { LegacyId = i }));

        await _decomposer.DecomposeBatchAsync(
            [new Treatment { Id = uuid, EventType = "Note", Mills = 1700000000000, Notes = "echo" }], WriteOrigin.Live);
        await _decomposer.DecomposeBatchAsync(
            [new Treatment { Id = "aaps-note-1", EventType = "Note", Mills = 1700000300000, Notes = "upload" }], WriteOrigin.Live);

        _noteRepoMock.Verify(
            x => x.AdoptOwnIdsAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { uuid })), It.IsAny<CancellationToken>()),
            Times.Once);
        _noteRepoMock.Verify(
            x => x.AdoptOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A treatment the Nightscout connector pulls under a <c>_id</c> Nightscout minted, whose
    /// identifier names a bolus write-back may have sent upstream, is that bolus's write-back echo: it takes
    /// the bolus's id and writes nothing, so the bolus keeps its attribution and any edit made since.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_WritesNothingForAWriteBackEcho()
    {
        using var pull = NightscoutPull.Begin();
        const string legacyId = "loop-sync-3a7c";
        _bolusRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { legacyId }, new HashSet<string>()));
        _bolusRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, string _, CancellationToken _) => ids.Where(i => i == legacyId).Select(i => new WriteBackSendable(i, null, null)));
        List<V4Models.Bolus>? written = null;
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => written = [.. records])
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);
        var echo = new Treatment
        {
            Id = "66f0a1b2c3d4e0f6a7b8c9d0", UpstreamIdentifier = legacyId, EventType = "Correction Bolus",
            Mills = 1700000000000, Insulin = 2.5, DataSource = "nightscout-connector",
        };
        var pulled = new Treatment
        {
            Id = "66f0a1b2c3d4e0f6a7b8c9d1", EventType = "Correction Bolus",
            Mills = 1700000300000, Insulin = 1, DataSource = "nightscout-connector",
        };

        var echoes = await _decomposer.ResolveStoredIdentitiesAsync([echo, pulled]);
        await _decomposer.DecomposeBatchAsync([echo, pulled], WriteOrigin.Live);

        echoes.Should().BeEquivalentTo([echo]);
        echo.Id.Should().Be(legacyId);
        written!.Select(b => b.LegacyId).Should().Equal("66f0a1b2c3d4e0f6a7b8c9d1");
    }

    /// <summary>
    /// A bolus write-back sent, pulled back. The copy is its echo, and writes nothing, when it is the
    /// document write-back sent, and when it is one half of a meal write-back split whatever it now
    /// says: that half names the whole meal's record, which it cannot be written to alone.
    /// </summary>
    [Theory]
    [InlineData(2.5, false)]
    [InlineData(4.0, true)]
    public async Task DecomposeBatchAsync_WritesNothingForTheCopyWriteBackSentOrForAChangedSplitHalf(double insulin, bool split)
    {
        using var pull = NightscoutPull.Begin();
        const string legacyId = "loop-sync-3a7c";
        var sent = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", legacyId);
        _bolusRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { legacyId }, new HashSet<string>()));
        _bolusRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriteBackSendable(
                legacyId, "aaps", WriteBackFingerprint.Stored(split ? [WriteBackFingerprint.Of(sent), "carbs-half"] : [WriteBackFingerprint.Of(sent)]))]);
        var bolusWrites = 0;
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => bolusWrites++)
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);

        await _decomposer.DecomposeBatchAsync(
            [PulledBolus("66f0a1b2c3d4e0f6a7b8c9d1", legacyId, insulin)], WriteOrigin.Live);

        bolusWrites.Should().Be(0);
    }

    /// <summary>
    /// A bolus sent whole, then being sent again, not yet confirmed. Each document of either send is an
    /// echo. Any other copy is an edit made upstream, unless the send under way splits the meal: then it
    /// may be one half of it, which cannot be written to the whole meal's record alone.
    /// </summary>
    [Theory]
    [InlineData(2.5, false, false)]
    [InlineData(3.0, false, false)]
    [InlineData(3.0, true, false)]
    [InlineData(4.0, false, true)]
    [InlineData(4.0, true, false)]
    public async Task DecomposeBatchAsync_ReadsEachDocumentOfASendUnderWayAsAnEcho(double insulin, bool sendingSplit, bool applied)
    {
        using var pull = NightscoutPull.Begin();
        const string legacyId = "loop-sync-3a7c";
        var sent = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", legacyId);
        var sending = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", legacyId, 3.0);
        _bolusRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { legacyId }, new HashSet<string>()));
        _bolusRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriteBackSendable(legacyId, "aaps", WriteBackFingerprint.Sending(
                WriteBackFingerprint.Of(sent),
                sendingSplit ? [WriteBackFingerprint.Of(sending), "carbs-half"] : [WriteBackFingerprint.Of(sending)],
                DateTimeOffset.UtcNow))]);
        var bolusWrites = 0;
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => bolusWrites++)
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);

        await _decomposer.DecomposeBatchAsync(
            [PulledBolus("66f0a1b2c3d4e0f6a7b8c9d1", legacyId, insulin)], WriteOrigin.Live);

        bolusWrites.Should().Be(applied ? 1 : 0);
    }

    /// <summary>
    /// A record whose carb intake the user deleted keeps a tombstone that still holds the split meal an
    /// earlier write-back sent. Its live bolus holds what write-back sent since, and governs: a pulled
    /// copy that differs from it is an upstream edit of the record, applied and stamped, not a changed
    /// half of a split meal.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_AppliesAnUpstreamEdit_WhenOnlyATombstoneHoldsAnOlderFingerprint()
    {
        using var pull = NightscoutPull.Begin();
        const string legacyId = "loop-sync-3a7c";
        var sent = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", legacyId);
        _bolusRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { legacyId }, new HashSet<string>()));
        _bolusRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriteBackSendable(legacyId, "aaps", WriteBackFingerprint.Of(sent))]);
        _carbRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriteBackSendable(legacyId, "aaps", WriteBackFingerprint.Stored(["bolus-half", "carbs-half"]), Live: false)]);
        List<V4Models.Bolus>? written = null;
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => written = [.. records])
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var edited = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d1", legacyId, 4.0);

        await _decomposer.DecomposeBatchAsync([edited], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Insulin.Should().Be(4.0);
        _keys.Applied.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new WriteBackSentRecord(legacyId, null, [WriteBackFingerprint.Of(edited)], RecordAccepted: true));
    }

    /// <summary>Recorded as applied, it would be taken for an echo on the next pull, and the new dose would never be stored.</summary>
    [Fact]
    public async Task DecomposeBatchAsync_AnUpstreamEditTheStoreRefuses_IsNotRecordedAsApplied()
    {
        using var pull = NightscoutPull.Begin();
        string[] legacyIds = ["loop-sync-3a7c", "loop-sync-5b8d"];
        _bolusRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(legacyIds.ToHashSet(), new HashSet<string>()));
        _bolusRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. legacyIds.Select(id => new WriteBackSendable(
                id, "aaps", WriteBackFingerprint.Of(PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", id))))]);
        RefuseWhere<V4Models.Bolus>(_bolusRepoMock, b => b.LegacyId == legacyIds[0]);

        var result = await _decomposer.DecomposeBatchAsync(
            [
                PulledBolus("66f0a1b2c3d4e0f6a7b8c9d1", legacyIds[0], 3.0),
                PulledBolus("66f0a1b2c3d4e0f6a7b8c9d2", legacyIds[1], 4.0),
            ], WriteOrigin.Live);

        result.Rejected.Keys.Should().Equal(0);
        _keys.Applied.Select(a => a.LegacyId).Should().Equal(legacyIds[1]);
    }

    /// <summary>
    /// A pump suspend that is an upstream edit of a record write-back sent opens its suspension span under the
    /// record's owner, as the device event beside it is stored.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_AnUpstreamEditOfAPumpSuspend_OpensItsSpanUnderTheOwner()
    {
        using var pull = NightscoutPull.Begin();
        const string legacyId = "suspend-sync-3a7c";
        var sent = PulledSuspend("66f0a1b2c3d4e0f6a7b8c9d0", legacyId, "sent");
        _deviceEventRepoMock
            .Setup(x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { legacyId }, new HashSet<string>()));
        _deviceEventRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriteBackSendable(legacyId, "aaps", WriteBackFingerprint.Of(sent))]);
        _deviceEventRepoMock
            .Setup(x => x.GetKeyedTimelineAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        List<StateSpan> spans = [];
        _stateSpanServiceMock
            .Setup(x => x.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((StateSpan span, WriteOrigin _, CancellationToken _) => spans.Add(span))
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) => span);

        await _decomposer.DecomposeBatchAsync([PulledSuspend("66f0a1b2c3d4e0f6a7b8c9d1", legacyId, "edited")], WriteOrigin.Live);

        spans.Should().ContainSingle().Which.Source.Should().Be("aaps");
    }

    private static Treatment PulledSuspend(string id, string identifier, string notes) => new()
    {
        Id = id,
        UpstreamIdentifier = identifier,
        EventType = "Pump Suspend",
        Notes = notes,
        Mills = 1700000000000,
        DataSource = "nightscout-connector",
    };

    /// <summary>The real keys, recording what is stamped as an applied upstream edit instead of writing it.</summary>
    private sealed class SentRecordingKeys(IDecomposedTreatmentKeys keys) : DelegatingDecomposedTreatmentKeys(keys)
    {
        public List<WriteBackSentRecord> Applied { get; } = [];

        public override Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        {
            Applied.AddRange(records);
            return Task.CompletedTask;
        }
    }

    private static readonly DateTime PulledAt = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime;

    private static Treatment PulledBolus(string id, string? identifier, double insulin = 2.5) => new()
    {
        Id = id, UpstreamIdentifier = identifier, EventType = "Correction Bolus",
        Mills = 1700000000000, Insulin = insulin, DataSource = "nightscout-connector",
    };

    /// <summary>
    /// Treatment write-back sends a legacy id that is neither an ObjectId nor a uuid as its hash, in
    /// <c>_id</c> and <c>identifier</c> alike, and 15.0.7 and later keep only the identifier. The copy
    /// is pointed at the treatment the hash names; a treatment only an import wrote is the
    /// upstream's own record, so the pull updates it.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_UpdatesTheTreatmentAPulledHashNames_WhenWriteBackNeverSentIt()
    {
        using var pull = NightscoutPull.Begin();
        const string legacyId = "syn-3a7c0e9f1b2d4c6e";
        var hash = MongoObjectId.Coerce(legacyId)!;
        _bolusRepoMock
            .Setup(x => x.ResolveHashedLegacyIdsAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken _) =>
                ids.Where(i => i == hash && from <= PulledAt && PulledAt <= to).Select(i => new WireLegacyId(i, legacyId)));
        List<V4Models.Bolus>? written = null;
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => written = [.. records])
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);
        var copy = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", hash, insulin: 0);

        await _decomposer.DecomposeBatchAsync([copy], WriteOrigin.Live);

        copy.Id.Should().Be(legacyId);
        written!.Select(b => (b.LegacyId, b.Insulin)).Should().Equal((legacyId, 0d));
    }

    [Fact]
    public async Task DecomposeBatchAsync_WritesNothingForTheEchoOfATreatmentAPulledHashNames()
    {
        using var pull = NightscoutPull.Begin();
        const string legacyId = "syn-3a7c0e9f1b2d4c6e";
        var hash = MongoObjectId.Coerce(legacyId)!;
        _bolusRepoMock
            .Setup(x => x.ResolveHashedLegacyIdsAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken _) =>
                ids.Where(i => i == hash && from <= PulledAt && PulledAt <= to).Select(i => new WireLegacyId(i, legacyId)));
        _bolusRepoMock
            .Setup(x => x.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), "nightscout-connector", It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, string _, CancellationToken _) => ids.Where(i => i == legacyId).Select(i => new WriteBackSendable(i, null, null)));
        var bolusWrites = 0;
        _bolusRepoMock
            .Setup(x => x.BulkUpsertAsync(It.IsAny<IEnumerable<V4Models.Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => bolusWrites++)
            .ReturnsAsync((IEnumerable<V4Models.Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);

        await _decomposer.DecomposeBatchAsync([PulledBolus(hash, hash)], WriteOrigin.Live);

        bolusWrites.Should().Be(0);
    }

    /// <summary>
    /// An earlier write-back sent an edit under the id the treatment was served by, whatever its
    /// legacy id: its own uuid up to v0.2.3, that uuid's prefix from v0.2.4. That copy is pointed at
    /// the treatment too.
    /// </summary>
    [Theory]
    [InlineData("0198c2a41f3b7c2d9e556a1b")]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f")]
    public async Task ResolveStoredIdentitiesAsync_PointsAPulledCopyNamingATreatmentByItsServedIdAtItsLegacyId(string servedId)
    {
        using var pull = NightscoutPull.Begin();
        _carbRepoMock
            .Setup(x => x.ResolveKeyedOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                ids.Where(i => i == servedId).Select(i => new WireLegacyId(i, "65a1b2c3d4e5f60718293a4b")));
        var copy = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", servedId);

        await _decomposer.ResolveStoredIdentitiesAsync([copy]);

        copy.Id.Should().Be("65a1b2c3d4e5f60718293a4b");
    }

    /// <summary>
    /// A connector sync selects the treatments to publish, resolves them for their fingerprints, and
    /// decomposes them. Each treatment's identity is looked up once across the three, and the
    /// selection, a read, gives no record an id: that waits for the publish.
    /// </summary>
    [Fact]
    public async Task ASync_LooksEachIdentityUpOnce_AndGivesARecordItsIdOnlyWhenPublishing()
    {
        using var pull = NightscoutPull.Begin();
        const string wireId = "0198c2a41f3b7c2d9e556a1b";
        var adopted = 0;
        _bolusRepoMock
            .Setup(x => x.FindUnkeyedOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UnkeyedOwnId(wireId, WriteBackMaySend: false)]);
        _bolusRepoMock
            .Setup(x => x.AdoptOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => adopted++)
            .ReturnsAsync([new V4Models.Bolus { LegacyId = wireId }]);
        var copy = PulledBolus("66f0a1b2c3d4e0f6a7b8c9d0", wireId);

        var selected = await _decomposer.SelectForRepublishAsync("nightscout-connector", [copy]);
        adopted.Should().Be(0);
        await _decomposer.ResolveStoredIdentitiesAsync(selected.Decompose);
        adopted.Should().Be(1);
        await _decomposer.DecomposeBatchAsync([copy], WriteOrigin.Live);

        selected.Decompose.Should().Equal(copy);
        copy.Id.Should().Be(wireId);
        adopted.Should().Be(1);
        _bolusRepoMock.Verify(
            x => x.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _bolusRepoMock.Verify(
            x => x.FindUnkeyedOwnIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static void NothingHeld<TRepo, TRecord>(Mock<TRepo> repo)
        where TRepo : class, ILegacyKeyedRepository<TRecord>
        where TRecord : class, V4Models.IV4Record
    {
        repo.HoldingNothing<TRepo, TRecord>();
    }
}
