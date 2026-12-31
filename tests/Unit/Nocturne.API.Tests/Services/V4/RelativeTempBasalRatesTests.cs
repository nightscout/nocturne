using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class RelativeTempBasalRatesTests
{
    private static TempBasal Percent(double percent, double? rate, double? scheduled = 1.0) =>
        new() { Percent = percent, Rate = rate, ScheduledRate = scheduled };

    [Theory]
    [InlineData(-20, 0.5, null)]
    [InlineData(-20, 0.9, 0.9)]
    [InlineData(-50, 0.5, 0.5)]
    public void AnEditOfThePercent_DropsOnlyTheRateItEchoes(double percent, double sentRate, double? kept)
    {
        var edited = Percent(percent, sentRate);

        RelativeTempBasalRates.ForgetEchoedRate(edited, stored: Percent(-50, 0.5));

        (edited.Rate, edited.ScheduledRate).Should().Be((kept, kept is null ? null : 1.0));
    }

    [Theory]
    [InlineData(0.8, 0.4, true)]
    [InlineData(null, null, false)]
    public async Task ARateIsMarkedAsTheSchedules_OnlyWhenAScheduleGaveIt(double? scheduled, double? rate, bool fromSchedule)
    {
        var rates = new Mock<IBasalRateResolver>();
        rates.Setup(r => r.FindBasalRatesAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>())).ReturnsAsync([scheduled]);
        var temp = Percent(-50, rate: null, scheduled: null);

        await TempBasalTestDeps.Rates(rates.Object).ResolveAsync([temp], CancellationToken.None);

        (temp.Rate, temp.ScheduledRate, temp.RateFromSchedule).Should().Be((rate, scheduled, fromSchedule));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARateIsReadAsAapsReadsTheSchedule_AndTheScopeKeepsItsOwnReading(bool fails)
    {
        var convention = new ScheduleConvention { Reading = ScheduleReading.Nightscout };
        ScheduleReading? readUnder = null;
        var rates = new Mock<IBasalRateResolver>();
        rates.Setup(r => r.FindBasalRatesAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Yield();
                readUnder = convention.Reading;
                return fails ? throw new InvalidOperationException() : [1.0];
            });

        var resolve = () => new RelativeTempBasalRates(rates.Object, convention)
            .ResolveAsync([Percent(-50, rate: null)], CancellationToken.None);

        if (fails)
            await resolve.Should().ThrowAsync<InvalidOperationException>();
        else
            await resolve();
        readUnder.Should().Be(ScheduleReading.Aaps);
        convention.Reading.Should().Be(ScheduleReading.Nightscout);
    }
}
