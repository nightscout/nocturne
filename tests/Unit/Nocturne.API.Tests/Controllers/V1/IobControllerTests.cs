using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V1;

public class IobControllerTests
{
    private const long Now = 1_700_000_000_000;

    private readonly Mock<IIobCobReader> _reader = new();
    private readonly Mock<IIobCobSeriesReader> _series = new();
    private readonly IobController _sut;

    public IobControllerTests() =>
        _sut = new IobController(
            Mock.Of<IIobCalculator>(),
            _reader.Object,
            _series.Object,
            new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Now)));

    [Fact]
    public async Task GetCurrentIob_AnUnknownIob_IsAnEmptyBody()
    {
        _reader.Setup(r => r.ReadFreshTotalAsync(Now, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(
                new IobResult { Source = "Care Portal", BasalIob = 0.2 }, null,
                new IobCobInputs([], [], [], PumpSuspensions.None)));

        var result = await _sut.GetCurrentIob();

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeEquivalentTo(new IobResult());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.25)]
    public async Task GetCurrentIob_TheActivity_IsNullWhenUnknownAndTheValueOtherwise(double? activity)
    {
        _reader.Setup(r => r.ReadFreshTotalAsync(Now, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(
                new IobResult { Iob = 1.5, BolusIob = 1.5, Activity = activity, Source = "Care Portal" }, null,
                new IobCobInputs([], [], [], PumpSuspensions.None)));

        var result = await _sut.GetCurrentIob();

        var iob = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;
        iob.Iob.Should().Be(1.5);
        iob.Activity.Should().Be(activity);
    }

    [Theory]
    [InlineData(false, 1.5)]
    [InlineData(true, null)]
    public async Task GetIobFromTreatments_IsAnEmptyBody_WhereHiddenInsulinCouldAct(bool lacksHidden, double? expected)
    {
        _reader.Setup(r => r.ReadInputsAsync(Now - 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobInputs([], [], [], PumpSuspensions.None) { LacksHiddenInsulin = lacksHidden });
        var calculator = Mock.Of<IIobCalculator>(c => c.CalculateFromTreatmentsAsync(
            It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>>(), It.IsAny<PumpSuspensions>(), Now - 1, It.IsAny<CancellationToken>())
            == Task.FromResult(new IobResult { Iob = 1.5, BolusIob = 1.5 }));

        var result = await new IobController(calculator, _reader.Object, _series.Object, TimeProvider.System).GetIobFromTreatments(Now - 1);

        var iob = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Subject;
        (iob.Iob, iob.BolusIob).Should().Be((expected, expected));
    }

    [Fact]
    public async Task GetCurrentIob_AtARequestedTime_IsNoLiveRead()
    {
        _reader.Setup(r => r.ReadTotalAsync(Now - 1, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(new IobResult { Iob = 2 }, null, new IobCobInputs([], [], [], PumpSuspensions.None)));

        var result = await _sut.GetCurrentIob(Now - 1);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<IobResult>().Which.Iob.Should().Be(2);
    }

    [Fact]
    public async Task GetHourlyIob_AnUnknownTickHasNoParts_AndAKnownOneFillsAMissingPartWithZero()
    {
        _series.Setup(s => s.ReadSeriesAsync(It.IsAny<IobCobSeriesWindow>(), Now, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobSeriesReading(
                [
                    new IobCobTick(Now - 600_000, null, IobCobSource.Calculated, null, IobCobSource.Calculated, 0.4, 0.1),
                    new IobCobTick(Now - 300_000, 1.5, IobCobSource.Calculated, null, IobCobSource.Calculated),
                ],
                [], [], [], PumpSuspensions.None,
                new TherapyTimeline([new TherapySegment(0, Now, new TherapySnapshot(
                    null, 30.0, null, null, 0,
                    [new ScheduleEntry { TimeAsSeconds = 0, Value = 50 }],
                    [new ScheduleEntry { TimeAsSeconds = 0, Value = 10 }]))]),
                new ScheduledBasal([], [])));

        var result = await _sut.GetHourlyIob(hours: 1);

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<HourlyIobResponse>().Subject.Data;
        data[0].TotalIOB.Should().BeNull();
        data[0].BolusIOB.Should().BeNull();
        data[0].BasalIOB.Should().BeNull();
        data[1].BolusIOB.Should().Be(0);
        data[1].BasalIOB.Should().Be(0);
    }
}
