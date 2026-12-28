using FluentAssertions;
using Moq;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.ChartData.Stages;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;

namespace Nocturne.API.Tests.Services.ChartData.Stages;

public class DtoMappingStageTests
{
    private const long StartTime = 1700000000000L;
    private const long EndTime = 1700086400000L;

    private readonly Mock<ITreatmentFoodService> _mockTreatmentFoodService;
    private readonly DtoMappingStage _stage;

    public DtoMappingStageTests()
    {
        _mockTreatmentFoodService = new Mock<ITreatmentFoodService>();
        _stage = new DtoMappingStage(_mockTreatmentFoodService.Object);
    }

    private static SensorGlucose Reading(double minutes, double mgdl = 120) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + (long)(minutes * 60000)).UtcDateTime,
        Mgdl = mgdl,
    };

    [Fact]
    public async Task ExecuteAsync_MarksTheReadingThatStartsARunAfterAGapInvalidReadingsDoNotClose()
    {
        var trusted = new[] { 0, 5, 10, 15, 20, 45, 50 }.Select(m => Reading(m)).ToList();
        var invalid = new[] { 25, 30, 35, 40 }.Select(m => Reading(m, 20)).ToList();

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                SensorGlucoseList = trusted,
                InvalidSensorGlucoseList = invalid,
            },
            CancellationToken.None);

        result.GlucoseGapLimitMinutes.Should().Be(15);
        result.GlucoseData.Where(p => p.StartsRun).Select(p => p.Time)
            .Should().Equal(StartTime + 45 * 60000L);
        result.InvalidGlucoseData.Should().OnlyContain(p => !p.StartsRun);
    }

    [Fact]
    public async Task ExecuteAsync_TakesTheGapLimitFromTheCadenceOfTheSeriesWhateverOrderItArrivesIn()
    {
        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                SensorGlucoseList = [.. Enumerable.Range(0, 10).Select(m => Reading(m)).Reverse()],
            },
            CancellationToken.None);

        result.GlucoseGapLimitMinutes.Should().Be(3);
    }

    [Fact]
    public async Task ExecuteAsync_JudgesTheFirstReadingAgainstTheLastReadingBeforeTheWindow()
    {
        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                SensorGlucoseList = [Reading(60), Reading(65), Reading(70)],
                SensorGlucoseBefore = Reading(0),
            },
            CancellationToken.None);

        result.GlucoseData.Select(p => p.StartsRun).Should().Equal(true, false, false);
    }

    /// <summary>Two sources can hold a meal under one legacy id, each with its own foods.</summary>
    [Fact]
    public async Task A_food_with_an_offset_names_the_carbs_it_belongs_to_and_labels_only_them()
    {
        CarbIntake Meal(string source) => new()
        {
            Id = Guid.NewGuid(),
            LegacyId = "meal",
            DataSource = source,
            Carbs = 40,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
        };
        var (other, meal) = (Meal("other"), Meal("this"));
        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new TreatmentFood { CarbIntakeId = meal.Id, Carbs = 30, FoodName = "Pasta" },
                new TreatmentFood { CarbIntakeId = meal.Id, Carbs = 10, FoodName = "Cake", TimeOffsetMinutes = 30 },
            ]);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, DisplayCarbIntakes = [other, meal] },
            CancellationToken.None);

        result.CarbMarkers.Select(m => (m.RecordId, m.TreatmentId, m.Label, m.IsOffset)).Should().BeEquivalentTo(
            new (Guid?, string?, string?, bool)[]
            {
                (other.Id, "meal", null, false), (meal.Id, "meal", "Pasta", false), (meal.Id, "meal", "Cake", true),
            });
    }

    [Fact]
    public async Task ExecuteAsync_MapsAllMarkersAndSpans()
    {
        // Arrange
        var now = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 3600_000).UtcDateTime;

        var glucose = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = now,
            Mgdl = 120,
        };

        var bolus = new Bolus
        {
            Id = Guid.NewGuid(),
            Timestamp = now,
            Insulin = 2.5,
        };

        var carbIntakeId = Guid.NewGuid();
        var carbIntake = new CarbIntake
        {
            Id = carbIntakeId,
            Timestamp = now,
            Carbs = 30.0,
        };

        var bgCheck = new BGCheck
        {
            Id = Guid.NewGuid(),
            Timestamp = now,
            Glucose = 110,
            Units = GlucoseUnit.MgDl,
        };

        var deviceEvent = new DeviceEvent
        {
            Id = Guid.NewGuid(),
            Timestamp = now,
            EventType = DeviceEventType.SiteChange,
        };

        var tempBasal = new TempBasal
        {
            Id = Guid.NewGuid(),
            StartTimestamp = now,
            EndTimestamp = now.AddHours(1),
            Rate = 0.8,
            Origin = TempBasalOrigin.Manual,
        };

        var systemEvent = new SystemEvent
        {
            Id = "evt-1",
            Mills = StartTime + 1000,
            EventType = SystemEventType.Alarm,
            Category = SystemEventCategory.Cgm,
        };

        var definitionId = Guid.NewGuid();
        var trackerDef = TrackerDefinition.Restore(
            definitionId, "G7 Sensor", TrackerCategory.Consumable, TrackerMode.Duration, lifespanHours: 10);

        var trackerInstance = new TrackerInstance
        {
            Id = Guid.NewGuid(),
            StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
            Definition = trackerDef,
        };

        var pumpModeSpan = new StateSpan
        {
            Id = "span-1",
            Category = StateSpanCategory.PumpMode,
            State = "Automatic",
            StartTimestamp = now,
            EndTimestamp = now.AddHours(1),
        };

        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.PumpMode] = [pumpModeSpan],
            [StateSpanCategory.Profile] = [],
            [StateSpanCategory.Override] = [],
            [StateSpanCategory.Exercise] = [],
            [StateSpanCategory.Illness] = [],
            [StateSpanCategory.Travel] = [],
        };

        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var context = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            SensorGlucoseList = [glucose],
            DisplayBoluses = [bolus],
            DisplayCarbIntakes = [carbIntake],
            BgCheckList = [bgCheck],
            DeviceEventList = [deviceEvent],
            DisplayTempBasals = [tempBasal],
            SystemEvents = [systemEvent],
            Trackers = [trackerDef],
            RunningTrackers = [trackerInstance],
            StateSpans = stateSpans,
        };

        // Act
        var result = await _stage.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.GlucoseData.Should().HaveCount(1);
        result.BolusMarkers.Should().HaveCount(1);
        result.CarbMarkers.Should().HaveCount(1);
        result.BgCheckMarkers.Should().HaveCount(1);
        result.DeviceEventMarkers.Should().HaveCount(1);
        result.PumpModeSpans.Should().HaveCount(1);
        result.PumpModeSpans[0].State.Should().Be("Automatic");
        result.ProfileSpans.Should().BeEmpty();
        result.OverrideSpans.Should().BeEmpty();
        result.ActivitySpans.Should().BeEmpty();
        result.BasalDeliverySpans.Should().HaveCount(1);
        result.TempBasalSpans.Should().HaveCount(1);
        result.SystemEventMarkers.Should().HaveCount(1);
        result.TrackerMarkers.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SaysThatTheBasalShowsABolusOnlyWhereItsTempBasalIsDrawn(bool drawn)
    {
        var bolus = new Bolus { Id = Guid.NewGuid(), Timestamp = Reading(0).Timestamp, Insulin = 3 };
        var copy = new TempBasal
        {
            Id = Guid.NewGuid(),
            StartTimestamp = bolus.Timestamp,
            EndTimestamp = bolus.Timestamp.AddHours(2),
            Rate = 2.5,
        }.AtSchedule(1, bolus);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                DisplayBoluses = [bolus],
                TempBasalList = [copy],
                DisplayTempBasals = drawn ? [copy] : [],
            },
            CancellationToken.None);

        result.BolusMarkers.Single().ExtendedPartInBasal.Should().Be(drawn);
    }

    [Fact]
    public async Task ExecuteAsync_DrawsALoopSuspensionAsTheLoopOffInThePumpModeLane()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        StateSpan Span(string id, StateSpanCategory category, string state, int from, int? to) => new()
        {
            Id = id,
            Category = category,
            State = state,
            StartTimestamp = start.AddMinutes(from),
            EndTimestamp = to is { } end ? start.AddMinutes(end) : null,
            Metadata = new() { ["notes"] = "private" },
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
                {
                    [StateSpanCategory.PumpMode] = [Span("auto", StateSpanCategory.PumpMode, "Automatic", 0, null)],
                    [StateSpanCategory.LoopSuspension] =
                    [
                        Span("no-length", StateSpanCategory.LoopSuspension, "Suspended", 50, 50),
                        Span("running", StateSpanCategory.LoopSuspension, "Running", 40, 45),
                        Span("off", StateSpanCategory.LoopSuspension, "Suspended", 10, 40),
                    ],
                },
            },
            CancellationToken.None);

        result.PumpModeSpans.Select(s => (s.Id, s.State)).Should().Equal(("off", "Off"), ("auto", "Automatic"));
        var off = result.PumpModeSpans[0];
        off.Category.Should().Be(StateSpanCategory.LoopSuspension);
        (off.EndMills - off.StartMills).Should().Be(30 * 60_000);
        off.Metadata.Should().BeNull("the lane is read without the treatments scope");
    }

    /// <remarks>Minutes from the start of the window; no end is open.</remarks>
    [Theory]
    [InlineData("Off", 12, 40, "10-12")]
    [InlineData("Suspended", 12, 40, "10-12")]
    [InlineData("Off", 12, 30, "10-12 30-40")]
    [InlineData("Off", 5, null, "")]
    [InlineData("Automatic", 12, 30, "10-40")]
    public async Task ExecuteAsync_DrawsTheTimeAStatusReportsAsOffOrSuspendedOnce(string state, int from, int? to, string expected)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        StateSpan Span(string id, StateSpanCategory category, string spanState, int spanFrom, int? spanTo) => new()
        {
            Id = id,
            Category = category,
            State = spanState,
            StartTimestamp = start.AddMinutes(spanFrom),
            EndTimestamp = spanTo is { } end ? start.AddMinutes(end) : null,
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                NowMills = StartTime + 60 * 60_000,
                StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
                {
                    [StateSpanCategory.PumpMode] = [Span("status", StateSpanCategory.PumpMode, state, from, to)],
                    [StateSpanCategory.LoopSuspension] = [Span("treatment", StateSpanCategory.LoopSuspension, "Suspended", 10, 40)],
                },
            },
            CancellationToken.None);

        var pieces = result.PumpModeSpans.Where(s => s.Category == StateSpanCategory.LoopSuspension).OrderBy(s => s.StartMills).ToList();
        string.Join(" ", pieces.Select(s => $"{(s.StartMills - StartTime) / 60_000}-{(s.EndMills - StartTime) / 60_000}"))
            .Should().Be(expected);
        pieces.Select(s => s.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ExecuteAsync_DrawsExactlyTheDrawnActivityCategories()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        var stateSpans = Enum.GetValues<StateSpanCategory>().ToDictionary(
            category => category,
            category => (IEnumerable<StateSpan>)
            [
                new StateSpan
                {
                    Id = $"span-{category}",
                    Category = category,
                    State = "On",
                    StartTimestamp = start,
                    EndTimestamp = start.AddHours(1),
                },
            ]);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, StateSpans = stateSpans },
            CancellationToken.None);

        result.ActivitySpans.Select(s => s.Category)
            .Should().BeEquivalentTo(StateSpanCategories.DrawnActivities);
    }

    [Fact]
    public async Task ExecuteAsync_DataExclusions_DrawOnlyTheSpansStatisticsLeaveOut()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        StateSpan Span(string id, DateTime? end) => new()
        {
            Id = id,
            Category = StateSpanCategory.DataExclusion,
            State = "UserMarked",
            StartTimestamp = start.AddHours(2),
            EndTimestamp = end,
        };
        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.DataExclusion] =
            [
                Span("closed", start.AddHours(3)),
                Span("open", null),
                Span("empty", start.AddHours(2)),
                Span("inverted", start.AddHours(1)),
            ],
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, StateSpans = stateSpans },
            CancellationToken.None);

        result.DataExclusionSpans.Select(s => s.Id).Should().Equal("closed", "open");
    }

    private async Task<List<ChartStateSpanDto>> ShadedAsync(params StateSpan[] spans)
    {
        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
                {
                    [StateSpanCategory.DataExclusion] = spans,
                },
            },
            CancellationToken.None);
        return result.DataExclusionSpans;
    }

    private static StateSpan Unnamed(string kind, int startMinute, int? endMinute)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        return new()
        {
            Category = StateSpanCategory.DataExclusion,
            State = kind,
            StartTimestamp = start.AddMinutes(startMinute),
            EndTimestamp = endMinute is { } end ? start.AddMinutes(end) : null,
        };
    }

    [Theory]
    [InlineData(120)]
    [InlineData(null)]
    public async Task ExecuteAsync_ADataExclusionWithoutAnId_KeepsItsKeyWhenOnlyItsStartMoves(int? end)
    {
        var first = (await ShadedAsync(Unnamed("UserMarked", 0, end))).Should().ContainSingle().Subject;
        var later = (await ShadedAsync(Unnamed("UserMarked", 5, end))).Should().ContainSingle().Subject;

        later.Id.Should().NotBeEmpty().And.Be(first.Id);
        later.StartMills.Should().Be(StartTime + 5 * 60_000);
    }

    [Fact]
    public async Task ExecuteAsync_DataExclusionsWithoutAnId_HaveAKeyEach()
    {
        var shaded = await ShadedAsync(
            Unnamed("UserMarked", 0, 60), Unnamed("SensorError", 0, 60), Unnamed("UserMarked", 90, 120),
            Unnamed("UserMarked", 100, null));

        shaded.Select(s => s.Id).Should().HaveCount(4).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ExecuteAsync_DataExclusionsAlikeInKindAndEnd_DrawTheLongest()
    {
        var shaded = await ShadedAsync(
            Unnamed("UserMarked", 30, 60), Unnamed("UserMarked", 10, 60), Unnamed("UserMarked", 20, 60));

        shaded.Should().ContainSingle().Which.StartMills.Should().Be(StartTime + 10 * 60_000);
    }

    [Fact]
    public async Task ExecuteAsync_TemporaryTargets_InMgdlWithoutCancelledOnes()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        StateSpan Target(string id, string state, int hour, Dictionary<string, object> metadata) => new()
        {
            Id = id,
            Category = StateSpanCategory.TemporaryTarget,
            State = state,
            StartTimestamp = start.AddHours(hour),
            EndTimestamp = start.AddHours(hour).AddMinutes(45),
            Metadata = metadata,
        };
        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.TemporaryTarget] =
            [
                Target("eating-soon", "Active", 2, new()
                {
                    ["units"] = "mg/dl", ["targetTop"] = 72.0, ["targetBottom"] = 72.0, ["reason"] = "Eating Soon",
                }),
                Target("hypo", "Active", 1, new() { ["targetTop"] = 8.9, ["targetBottom"] = 8.9 }),
                Target("cancelled", nameof(TemporaryTargetState.Cancelled), 3, new()
                {
                    ["targetTop"] = 90.0, ["targetBottom"] = 90.0,
                }),
                Target("no-bounds", "Active", 4, new()),
            ],
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, StateSpans = stateSpans },
            CancellationToken.None);

        result.TemporaryTargetSpans.Select(t => t.Id).Should().Equal("hypo", "eating-soon");
        result.TemporaryTargetSpans[0].Low.Should().BeApproximately(160.2, 0.5);
        result.TemporaryTargetSpans[0].High.Should().BeApproximately(160.2, 0.5);
        result.TemporaryTargetSpans[1].Should().BeEquivalentTo(new ChartTemporaryTargetDto
        {
            Id = "eating-soon",
            StartMills = StartTime + 2 * 3600_000,
            EndMills = StartTime + 2 * 3600_000 + 45 * 60_000,
            Low = 72,
            High = 72,
            Reason = "Eating Soon",
        });
    }

    [Fact]
    public async Task ExecuteAsync_TemporaryTargets_EndAtTheirCancel()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.TemporaryTarget] =
            [
                new StateSpan
                {
                    Id = "target",
                    Category = StateSpanCategory.TemporaryTarget,
                    State = nameof(TemporaryTargetState.Active),
                    StartTimestamp = start.AddHours(1),
                    EndTimestamp = start.AddHours(2),
                    Metadata = new() { ["targetTop"] = 140.0, ["targetBottom"] = 140.0 },
                },
                new StateSpan
                {
                    Id = "cancel",
                    Category = StateSpanCategory.TemporaryTarget,
                    State = nameof(TemporaryTargetState.Cancelled),
                    StartTimestamp = start.AddHours(1).AddMinutes(20),
                },
            ],
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, StateSpans = stateSpans },
            CancellationToken.None);

        result.TemporaryTargetSpans.Should().ContainSingle()
            .Which.EndMills.Should().Be(StartTime + 80 * 60_000);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("CaNcElLeD")]
    public async Task ExecuteAsync_TemporaryTargets_LeaveOutACancelledOneInAnyCase(string state)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.TemporaryTarget] =
            [
                new StateSpan
                {
                    Id = "cancelled",
                    Category = StateSpanCategory.TemporaryTarget,
                    State = state,
                    StartTimestamp = start.AddHours(1),
                    EndTimestamp = start.AddHours(1).AddMinutes(45),
                    Metadata = new() { ["targetTop"] = 90.0, ["targetBottom"] = 90.0 },
                },
            ],
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, StateSpans = stateSpans },
            CancellationToken.None);

        result.TemporaryTargetSpans.Should().BeEmpty();
    }

    [Theory]
    [InlineData("boost", ChartColor.PumpModeBoost)]
    [InlineData("EXERCISE", ChartColor.PumpModeExercise)]
    [InlineData("sLeEp", ChartColor.PumpModeSleep)]
    [InlineData("easeoff", ChartColor.PumpModeEaseOff)]
    [InlineData("Workout Mode", ChartColor.Override)]
    public async Task ExecuteAsync_OverrideSpans_ColourByTheirNameInAnyCase(string state, ChartColor expected)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.Override] =
            [
                new StateSpan
                {
                    Id = "override",
                    Category = StateSpanCategory.Override,
                    State = state,
                    StartTimestamp = start.AddHours(1),
                    EndTimestamp = start.AddHours(2),
                },
            ],
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, StateSpans = stateSpans },
            CancellationToken.None);

        result.OverrideSpans.Should().ContainSingle().Which.Color.Should().Be(expected);
    }

    [Theory]
    [InlineData("Running", "Running")]
    [InlineData(null, "Custom")]
    public async Task ExecuteAsync_OnlyAnOverrideIsCalledByTheNameItWasGiven(string? name, string expected)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        StateSpan Span(StateSpanCategory category, string state) => new()
        {
            Id = category.ToString(),
            Category = category,
            State = state,
            StartTimestamp = start.AddHours(1),
            EndTimestamp = start.AddHours(2),
            Metadata = name is null ? null : new() { ["name"] = name },
        };
        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.Override] = [Span(StateSpanCategory.Override, "Custom")],
            [StateSpanCategory.PumpMode] = [Span(StateSpanCategory.PumpMode, "Automatic")],
        };

        var result = await _stage.ExecuteAsync(
            new ChartDataContext { StartTime = StartTime, EndTime = EndTime, StateSpans = stateSpans },
            CancellationToken.None);

        result.OverrideSpans.Should().ContainSingle().Which.State.Should().Be(expected);
        result.PumpModeSpans.Should().ContainSingle().Which.State.Should().Be("Automatic");
    }

    [Fact]
    public async Task ExecuteAsync_CarbMarkerLabelsCutToTwentyCharactersNeverEndOnHalfASurrogatePair()
    {
        var carbIntake = new CarbIntake
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
            Carbs = 30.0,
        };
        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 0, FoodName = new string('b', 19) + "\U0001F600tail" },
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 30, FoodName = new string('o', 19) + "\U0001F600tail" },
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 60, FoodName = null },
            ]);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>(),
                DisplayCarbIntakes = [carbIntake],
            },
            CancellationToken.None);

        result.CarbMarkers.Single(m => !m.IsOffset).Label.Should().Be(new string('b', 19));
        result.CarbMarkers.Where(m => m.IsOffset).Select(m => m.Label)
            .Should().BeEquivalentTo([new string('o', 19), null]);
    }

    [Fact]
    public async Task ExecuteAsync_CarbMarkerLabelsJoinTheFoodNamesOfOneOffset()
    {
        var carbIntake = new CarbIntake
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
            Carbs = 30.0,
        };
        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 0, FoodName = "Egg" },
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 0, FoodName = "Ham" },
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 90, FoodName = "Rice" },
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 90, FoodName = "Beans" },
                new TreatmentFood { CarbIntakeId = carbIntake.Id, TimeOffsetMinutes = 45, FoodName = "Soup", CarbsUnknown = true },
            ]);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>(),
                DisplayCarbIntakes = [carbIntake],
            },
            CancellationToken.None);

        result.CarbMarkers.Single(m => !m.IsOffset).Label.Should().Be("Egg, Ham");
        result.CarbMarkers.Single(m => m.IsOffset).Label.Should().Be("Rice, Beans");
    }

    [Fact]
    public async Task ExecuteAsync_SleepSessions_MapToSleepKindNotExercise()
    {
        // Arrange
        var overnightStart = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        var overnight = new SleepSession
        {
            Id = "sleep-1",
            StartTime = overnightStart,
            EndTime = overnightStart.AddHours(8),
            Type = SleepSessionType.Overnight,
        };
        var nap = new SleepSession
        {
            Id = "sleep-2",
            StartTime = overnightStart.AddHours(14),
            EndTime = overnightStart.AddHours(15),
            Type = SleepSessionType.Nap,
        };

        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var context = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>(),
            SleepSessions = [overnight, nap],
        };

        // Act
        var result = await _stage.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.ActivitySpans.Should().HaveCount(2);
        result.ActivitySpans.Should().OnlyContain(s => s.Kind == ChartSpanKind.Sleep);
        result.ActivitySpans.Should().OnlyContain(s => s.Category == null);
        result.ActivitySpans.Should().NotContain(s => s.Category == StateSpanCategory.Exercise);
        result.ActivitySpans.Should().OnlyContain(s => s.Color == ChartColor.ActivitySleep);

        var overnightSpan = result.ActivitySpans.Single(s => s.Id == "sleep-1");
        overnightSpan.State.Should().Be("Sleep");
        var napSpan = result.ActivitySpans.Single(s => s.Id == "sleep-2");
        napSpan.State.Should().Be("Nap");
    }

    [Fact]
    public async Task ExecuteAsync_ProfileStretches_CarryTheirActivationAndAKeyPerStretch()
    {
        var permanent = new ProfileActivation
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
            BaseProfileName = "Rhys",
            Percentage = 110,
            TimeshiftMs = 3_600_000,
            Phase = ProfileActivationPhase.Effective,
            Origin = ProfileActivationOrigin.Uploader,
        };
        var resolved = new Nocturne.Core.Contracts.Profiles.Resolvers.ResolvedProfileActivation(
            permanent, "Rhys", Nocturne.Core.Contracts.Profiles.Resolvers.ProfileScheduleSource.ProfileStore, null, null);
        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await _stage.ExecuteAsync(new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>(),
            ProfileSegments =
            [
                new(StartTime, StartTime + 3_600_000, resolved),
                new(StartTime + 7_200_000, EndTime, resolved),
            ],
        }, CancellationToken.None);

        result.ProfileSpans.Should().HaveCount(2);
        result.ProfileSpans.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        result.ProfileSpans.Should().OnlyContain(s =>
            s.Category == StateSpanCategory.Profile && s.Color == ChartColor.Profile && s.Metadata == null);
        var activation = result.ProfileSpans[0].ProfileActivation!;
        activation.BaseProfileName.Should().Be("Rhys");
        activation.Percentage.Should().Be(110);
        activation.TimeshiftHours.Should().Be(1);
        activation.Phase.Should().Be(ProfileActivationPhase.Effective);
    }

    [Fact]
    public async Task ExecuteAsync_OneActivationReadingOtherSchedulesPartWay_IsOneProfileSpan()
    {
        var activation = new ProfileActivation { Id = Guid.CreateVersion7(), BaseProfileName = "Rhys" };
        var other = new ProfileActivation { Id = Guid.CreateVersion7(), BaseProfileName = "Weekend" };
        static Nocturne.Core.Contracts.Profiles.Resolvers.ResolvedProfileActivation Read(
            ProfileActivation from, Nocturne.Core.Contracts.Profiles.Resolvers.ProfileScheduleSource source) =>
            new(from, from.BaseProfileName, source, null, null);
        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await _stage.ExecuteAsync(new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>(),
            ProfileSegments =
            [
                new(StartTime, StartTime + 1_000, Read(activation, Nocturne.Core.Contracts.Profiles.Resolvers.ProfileScheduleSource.ProfileStore)),
                new(StartTime + 1_000, StartTime + 2_000, Read(activation, Nocturne.Core.Contracts.Profiles.Resolvers.ProfileScheduleSource.BaseSnapshot)),
                new(StartTime + 2_000, EndTime, Read(other, Nocturne.Core.Contracts.Profiles.Resolvers.ProfileScheduleSource.ProfileStore)),
            ],
        }, CancellationToken.None);

        result.ProfileSpans.Select(s => (s.ProfileActivation!.BaseProfileName, s.StartMills, s.EndMills))
            .Should().Equal(("Rhys", StartTime, StartTime + 2_000), ("Weekend", StartTime + 2_000, EndTime));
    }

    [Fact]
    public async Task ExecuteAsync_ActivityStateSpans_MapToStateSpanKindWithCategory()
    {
        // Arrange
        var now = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + 3600_000).UtcDateTime;
        var exerciseSpan = new StateSpan
        {
            Id = "ex-1",
            Category = StateSpanCategory.Exercise,
            State = "Running",
            StartTimestamp = now,
            EndTimestamp = now.AddHours(1),
        };

        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.Exercise] = [exerciseSpan],
        };

        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var context = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            StateSpans = stateSpans,
        };

        // Act
        var result = await _stage.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.ActivitySpans.Should().HaveCount(1);
        var span = result.ActivitySpans[0];
        span.Kind.Should().Be(ChartSpanKind.StateSpan);
        span.Category.Should().Be(StateSpanCategory.Exercise);
        span.State.Should().Be("Running");
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise, 23, null)]
    [InlineData(StateSpanCategory.Exercise, 24, 24)]
    [InlineData(StateSpanCategory.Exercise, 500, 24)]
    [InlineData(StateSpanCategory.Illness, 500, null)]
    [InlineData(StateSpanCategory.Travel, 500, null)]
    [InlineData(StateSpanCategory.Override, 500, null)]
    public async Task ExecuteAsync_ASpanWithNoEnd_IsDrawnEndedOnceItsLongestRunIsPast(
        StateSpanCategory category, int nowHours, int? endHours)
    {
        const long hour = 3_600_000;
        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await _stage.ExecuteAsync(
            new ChartDataContext
            {
                StartTime = StartTime,
                EndTime = EndTime,
                NowMills = StartTime + nowHours * hour,
                StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
                {
                    [category] =
                    [
                        new StateSpan
                        {
                            Category = category,
                            State = "Running",
                            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime,
                        },
                    ],
                },
            },
            CancellationToken.None);

        result.ActivitySpans.Concat(result.OverrideSpans).Should().ContainSingle()
            .Which.EndMills.Should().Be(endHours is { } h ? StartTime + h * hour : null);
    }

    [Fact]
    public async Task ExecuteAsync_StepSeries_LeavesOutEmptyCountsAndPossibleRunningTotals()
    {
        StepCount Step(long offsetMs, int metric, int source) => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(StartTime + offsetMs).UtcDateTime,
            Metric = metric,
            Source = source,
            Type = source == StepCount.PossibleRunningTotalFlag ? StepCount.XDripStepsTotalType : null,
        };

        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var context = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>(),
            StepCountList =
            [
                Step(4_000, 500, 1),
                Step(1_000, 300, 0),
                Step(2_000, 9_000, StepCount.PossibleRunningTotalFlag),
                Step(3_000, 0, 0),
            ],
        };

        var result = await _stage.ExecuteAsync(context, CancellationToken.None);

        result.StepSeries.Select(p => (p.Time, p.Steps)).Should().Equal(
            (StartTime + 1_000, 300),
            (StartTime + 4_000, 500));
    }

    [Fact]
    public async Task ExecuteAsync_MapsInvalidReadingsApart_AndScalesTheAxisToShowThem()
    {
        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(StartTime).UtcDateTime;
        var context = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            StateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>(),
            SensorGlucoseList = [new SensorGlucose { Timestamp = at, Mgdl = 120 }],
            InvalidSensorGlucoseList =
                [new SensorGlucose { Timestamp = at.AddMinutes(5), Mgdl = 350, Quality = SensorGlucoseQuality.Invalid }],
        };

        var result = await _stage.ExecuteAsync(context, CancellationToken.None);

        result.GlucoseData.Select(g => g.Sgv).Should().Equal(120);
        result.InvalidGlucoseData.Select(g => g.Sgv).Should().Equal(350);
    }

    [Fact]
    public async Task ExecuteAsync_WithEmptyData_ReturnsEmptyCollections()
    {
        // Arrange
        var stateSpans = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>
        {
            [StateSpanCategory.PumpMode] = [],
            [StateSpanCategory.Profile] = [],
            [StateSpanCategory.Override] = [],
            [StateSpanCategory.Exercise] = [],
            [StateSpanCategory.Illness] = [],
            [StateSpanCategory.Travel] = [],
        };

        _mockTreatmentFoodService
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var context = new ChartDataContext
        {
            StartTime = StartTime,
            EndTime = EndTime,
            StateSpans = stateSpans,
        };

        // Act
        var result = await _stage.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.GlucoseData.Should().BeEmpty();
        result.BolusMarkers.Should().BeEmpty();
        result.CarbMarkers.Should().BeEmpty();
        result.BgCheckMarkers.Should().BeEmpty();
        result.DeviceEventMarkers.Should().BeEmpty();
        result.PumpModeSpans.Should().BeEmpty();
        result.ProfileSpans.Should().BeEmpty();
        result.OverrideSpans.Should().BeEmpty();
        result.ActivitySpans.Should().BeEmpty();
        result.BasalDeliverySpans.Should().BeEmpty();
        result.TempBasalSpans.Should().BeEmpty();
        result.SystemEventMarkers.Should().BeEmpty();
        result.TrackerMarkers.Should().BeEmpty();
    }
}
