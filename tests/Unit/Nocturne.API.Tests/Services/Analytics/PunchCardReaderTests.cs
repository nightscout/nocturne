using FluentAssertions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class PunchCardReaderTests
{
    private static readonly DateOnly Day = new(2026, 6, 1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
    private static readonly (DateTime Start, DateTime End) Window = StatisticsService.PunchCardRange(Day, Day, Zone);

    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBasalInjectionRepository> _injections = new();
    private readonly PunchCardReader _reader;

    public PunchCardReaderTests()
    {
        var statistics = new StatisticsService(TimeProvider.System);
        _glucose
            .Setup(r => r.GetForAnalyticsAsync(
                Window.Start, Window.End, null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync(
            [
                new SensorGlucose { Timestamp = Window.Start.AddHours(8), Mgdl = 110 },
                new SensorGlucose { Timestamp = Window.Start.AddHours(9), Mgdl = 130 },
            ]);
        _boluses
            .Setup(r => r.GetAsync(
                Window.Start, Window.End, null, null, int.MaxValue, 0, false, BolusKind.Manual, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Bolus { Timestamp = Window.Start.AddHours(8), Insulin = 4 }]);
        _carbs
            .Setup(r => r.GetAsync(
                Window.Start, Window.End, null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake { Timestamp = Window.Start.AddHours(8), Carbs = 45 }]);

        _reader = new PunchCardReader(
            _glucose.Object,
            _carbs.Object,
            new InsulinDeliveryReader(
                _boluses.Object,
                _carbs.Object,
                _tempBasals.Object,
                _injections.Object,
                MockStateSpans.Empty().Object,
                Mock.Of<IBasalSegmentService>(),
                Mock.Of<ITherapySettingsResolver>(),
                statistics,
                TimeProvider.System),
            statistics,
            TimeProvider.System);
    }

    [Fact]
    public async Task ReadAsync_WithTreatments_ReadsTheRecordsOfTheLocalDaysAndCountsThem()
    {
        var read = await _reader.ReadAsync(Day, Day, Zone, treatments: true, CancellationToken.None);

        var day = read.Card.Months.Should().ContainSingle().Subject.Days.Should().ContainSingle().Subject;
        day.TotalReadings.Should().Be(2);
        day.AverageGlucose.Should().Be(120);
        day.TotalBolus.Should().Be(4);
        day.TotalCarbs.Should().Be(45);
        read.Glucose.Should().HaveCount(2);
        read.Carbs.Should().ContainSingle();
        read.Insulin.ManualBoluses.Should().ContainSingle();
        read.TreatmentRecordCount.Should().Be(2, "one manual bolus and one carb intake");
    }

    [Fact]
    public async Task ReadAsync_WithoutTreatments_ReadsNoInsulinOrCarbRecord_AndTheirFiguresAreZero()
    {
        var read = await _reader.ReadAsync(Day, Day, Zone, treatments: false, CancellationToken.None);

        _boluses.Invocations.Should().BeEmpty();
        _carbs.Invocations.Should().BeEmpty();
        _tempBasals.Invocations.Should().BeEmpty();
        _injections.Invocations.Should().BeEmpty();
        var day = read.Card.Months.Should().ContainSingle().Subject.Days.Should().ContainSingle().Subject;
        day.TotalReadings.Should().Be(2);
        (day.TotalInsulin, day.TotalBolus, day.TotalBasal, day.TotalCarbs).Should().Be((0d, 0d, 0d, 0d));
        read.Carbs.Should().BeEmpty();
        read.TreatmentRecordCount.Should().Be(0);
    }
}
