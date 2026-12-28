using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class ScheduledBasalTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long Day = 24 * Hour;
    private static readonly long From = new DateTimeOffset(2024, 6, 3, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long To = From + Day;
    private static readonly long TempStart = From + 6 * Hour;
    private static readonly long TempEnd = TempStart + 2 * Hour;

    private static readonly IobCalculator Calculator = new(
        Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<IBasalSegmentService>(),
        Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object);

    private static TempBasal Temp(double rate, double? scheduledRate) => new()
    {
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(TempStart).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(TempEnd).UtcDateTime,
        Rate = rate,
        ScheduledRate = scheduledRate,
        Origin = TempBasalOrigin.Algorithm,
        Device = "pump",
    };

    private static TherapyTimeline Therapy() =>
        new([new TherapySegment(From - Day, To + Day, new TherapySnapshot(
            3, 30, TimeZoneInfo.Utc, null, 0,
            [new ScheduleEntry { TimeAsSeconds = 0, Value = 40 }],
            [new ScheduleEntry { TimeAsSeconds = 0, Value = 10 }]))]);

    /// <summary>
    /// Insulin that acted over the temp's two hours, with net insulin above schedule and IOB both
    /// built as Loop Analysis builds them.
    /// </summary>
    private static ActedInsulin ActedOverTheTemp(double profile, ScaleFactorInterval[] overrides, TempBasal temp)
    {
        var (clipped, evidence) = NetInsulinAboveSchedule.ClipTempBasals([temp], PumpSuspensions.None, To);
        var delivered = NetInsulinAboveSchedule.DeliveredFromSeries(
            [new BasalPoint { Timestamp = TempStart, Rate = temp.Rate!.Value, Origin = BasalDeliveryOrigin.Algorithm }],
            TempEnd, evidence);
        var scheduled = new ScheduledBasal(
            MockBasalSegments.Over(From - Day, To + Day, [new ScheduleEntry { TimeAsSeconds = 0, Value = profile }]), overrides);
        var ticks = IobCobSeries.Build(
            Calculator, Mock.Of<ICobCalculator>(), [], [], [temp], PumpSuspensions.None, Therapy(), scheduled, null,
            From, To, To, 5 * Minute);

        var inputs = new SettingsEvidenceInputs
        {
            Series = new DailyProfileInputs
            {
                Zone = TimeZoneInfo.Utc,
                Insulin = new NetInsulinAboveSchedule(delivered, scheduled.Segments(clipped), []),
                IobCob = ticks,
                IobCobIntervalMs = 5 * Minute,
                CalculatedIobCobTime = IntervalSet.Of(From, To),
            },
            Therapy = Therapy(),
        };
        var mask = LoopAnalysisMask.Build(new LoopAnalysisMasks(), From, To, TimeZoneInfo.Utc, inputs.Sources);
        var (acted, rejected) = new SettingsEvidenceContext(inputs, mask, From, To, listEpisodes: false)
            .InsulinActed(TempStart, TempEnd);
        rejected.Should().BeNull();
        return acted!.Value;
    }

    [Fact]
    public void AnExtendedBolus_IsMeasuredAgainstTheRateItBeganOnInIobAndInTheSegments()
    {
        var scheduled = new ScheduledBasal(
            [
                new BasalSegment(From, TempStart + Hour, 1.0, 1.0, "Default"),
                new BasalSegment(TempStart + Hour, To, 0.6, 0.6, "Default"),
            ], []);
        var temp = Temp(2.5, scheduledRate: null);
        temp.Origin = TempBasalOrigin.ExtendedBolus;

        scheduled.Under(temp, TempEnd - Minute).Should().Be(1.0);
        scheduled.Segments([temp]).Should().Contain(new RateSegment(TempStart, TempEnd, 1.0));
        ScheduledBasal.ReadStart([temp], TempEnd - Minute).Should().Be(TempStart);
        scheduled.Under(temp.WithSpan(TempStart + 90 * Minute, TempEnd), TempEnd - Minute).Should().Be(1.0, "a part of it is measured as the whole");

        temp.Origin = TempBasalOrigin.Manual;
        scheduled.Under(temp, TempEnd - Minute).Should().Be(0.6);
        ScheduledBasal.ReadStart([temp], TempEnd - Minute).Should().Be(TempEnd - Minute);
    }

    /// <summary>A schedule that steps down, under an override that starts at, before or after the step.</summary>
    [Theory]
    [InlineData(2, 3, "0-1:1 1-2:0.5 2-3:1 3-4:0.5")]
    [InlineData(1, 4, "0-1:1 1-4:1")]
    [InlineData(0, 4, "0-1:2 1-4:1")]
    public void Segments_FollowTheScheduleAndTheOverride_WithNoOverlap(int from, int to, string expected)
    {
        var steps = new ScheduledBasal(
            [new BasalSegment(From, From + Hour, 1.0, 1.0, "Default"), new BasalSegment(From + Hour, From + 4 * Hour, 0.5, 0.5, "Default")],
            [new ScaleFactorInterval(From + from * Hour, From + to * Hour, 2.0)]).Segments([]);

        string.Join(' ', steps.Select(s => System.FormattableString.Invariant($"{(s.Start - From) / Hour}-{(s.End - From) / Hour}:{s.Rate}")))
            .Should().Be(expected);
    }

    public static TheoryData<string, double, double, double?> Cases => new()
    {
        // The temp runs 1 U/h above the baseline that acted, 0.5 U/h, for two hours.
        { "an override and no device rate", 0.5, 1.5, null },
        // The device measured its temp against 0.8 U/h, not the profile's 1 U/h.
        { "a device rate unlike the profile", 1.0, 1.8, 0.8 },
        { "both, where the device rate wins", 0.5, 1.8, 0.8 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void InsulinActed_IsTheDeliveredInsulinAboveTheBaselineThatActed(
        string because, double overrideFactor, double rate, double? deviceRate)
    {
        var acted = ActedOverTheTemp(1.0, [new ScaleFactorInterval(From, To, overrideFactor)], Temp(rate, deviceRate));

        // The same delivery above a profile that is itself the baseline that acted.
        var reference = ActedOverTheTemp(rate - 1, [], Temp(rate, scheduledRate: null));

        acted.Net.Total.Should().BeApproximately(2, 1e-6, because);
        reference.IobAtEnd.Should().BeInRange(0.5, 2, "some of the two units is still on board when the block ends");
        acted.IobAtEnd.Should().BeApproximately(reference.IobAtEnd, 1e-6, because);
        acted.Acted.Should().BeApproximately(reference.Acted, 1e-6, because);
    }

    [Fact]
    public void Segments_ATempsDeviceRateReplacesTheScaledProfileOverTheTemp()
    {
        var temp = Temp(1.8, 0.8);

        var segments = new ScheduledBasal([new BasalSegment(From, To, 1.0, 1.0, "Default")], [new ScaleFactorInterval(From, To, 0.5)])
            .Segments([temp]);

        segments.Should().Equal(
            new RateSegment(From, TempStart, 0.5),
            new RateSegment(TempStart, TempEnd, 0.8),
            new RateSegment(TempEnd, To, 0.5));
    }

    [Fact]
    public void Under_ATempWithNoDeviceRate_ReadsTheScaledProfile()
    {
        var scheduled = new ScheduledBasal(
            [new BasalSegment(From, To, 1.0, 1.0, "Default")], [new ScaleFactorInterval(TempStart, TempEnd, 0.5)]);

        scheduled.Under(Temp(1.5, null), TempStart).Should().Be(0.5);
        scheduled.Under(Temp(1.5, null), TempEnd).Should().Be(1.0);
        scheduled.Under(Temp(1.5, 0.8), TempStart).Should().Be(0.8);
    }

    [Fact]
    public async Task AnOverrideThatEnded_ScalesTheScheduleOnlyWhileItRan()
    {
        var spans = MockStateSpans.With(new StateSpan
        {
            Category = StateSpanCategory.Override,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(TempStart).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(TempEnd).UtcDateTime,
            Metadata = new Dictionary<string, object> { ["insulinNeedsScaleFactor"] = 2.0 },
        });

        var scheduled = new ScheduledBasal(
            [new BasalSegment(From, To, 1.0, 1.0, "Default")], await ScheduledBasal.OverridesAsync(spans.Object, From, To, default));

        new[] { TempStart - 1, TempStart, TempEnd - 1, TempEnd }.Select(scheduled.At).Should().Equal(1.0, 2.0, 2.0, 1.0);
    }

    [Fact]
    public void WhereNoScheduleIsInForce_ThereIsNoRateUnlessTheTempCarriesOne()
    {
        var scheduled = new ScheduledBasal([new BasalSegment(From, TempStart, 1.0, 1.0, "Default")], []);

        scheduled.At(TempStart - 1).Should().Be(1.0);
        scheduled.At(TempStart).Should().BeNull();
        scheduled.Under(Temp(1.5, null), TempStart).Should().BeNull();
        scheduled.Under(Temp(1.5, 0.8), TempStart).Should().Be(0.8);
        new ScheduledBasal([], []).At(TempStart).Should().BeNull();
    }
}
