using Xunit;
using System.Text;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Tests;

public class TherapySnapshotScheduleTests
{
    private const long Epoch = 1_700_000_000_000L;
    private static readonly long MidnightUtc = Epoch - Epoch % 86_400_000L;

    private static long At(int hour) => MidnightUtc + hour * 3_600_000L;

    private static List<ScheduleEntry> TimeOnly(double night, double morning, double evening) =>
    [
        new() { Time = "22:00", Value = evening },
        new() { Time = "06:00", Value = morning },
        new() { Time = "00:00", Value = night },
    ];

    private static List<ScheduleEntry> WithSeconds(double night, double morning, double evening) =>
    [
        new() { Time = "22:00", Value = evening, TimeAsSeconds = 22 * 3600 },
        new() { Time = "06:00", Value = morning, TimeAsSeconds = 6 * 3600 },
        new() { Time = "00:00", Value = night, TimeAsSeconds = 0 },
    ];

    private static TherapySnapshot Snapshot(List<ScheduleEntry> entries) =>
        new(3, 30, null, null, 0, entries, entries);

    private static string Fingerprint(TherapySnapshot snapshot)
    {
        var sb = new StringBuilder();
        snapshot.AppendFingerprint(sb);
        return sb.ToString();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(22)]
    [InlineData(23)]
    public void EntriesCarryingOnlyTime_ResolveEveryScheduleAsTheSameEntriesWithTimeAsSeconds(int hour)
    {
        var timeOnly = Snapshot(TimeOnly(1.0, 0.8, 1.2));
        var withSeconds = Snapshot(WithSeconds(1.0, 0.8, 1.2));
        var at = At(hour);

        Assert.Equal(withSeconds.FindSensitivityAt(at), timeOnly.FindSensitivityAt(at));
        Assert.Equal(withSeconds.CarbRatioAt(at), timeOnly.CarbRatioAt(at));
    }

    [Fact]
    public void EntryWithOnlyTime_IsInForceFromItsTime()
    {
        var snapshot = Snapshot(TimeOnly(10, 8, 12));

        Assert.Equal(8, snapshot.FindSensitivityAt(At(12)));
        Assert.Equal(10, snapshot.FindSensitivityAt(At(3)));
    }

    [Fact]
    public void SnapshotsDifferingOnlyInTimeVersusTimeAsSeconds_FingerprintIdentically()
    {
        Assert.Equal(
            Fingerprint(Snapshot(WithSeconds(1.0, 0.8, 1.2))),
            Fingerprint(Snapshot(TimeOnly(1.0, 0.8, 1.2))));
    }

    [Fact]
    public void SnapshotsWithEntriesAtDifferentTimes_FingerprintDifferently()
    {
        var later = TimeOnly(1.0, 0.8, 1.2);
        later[1].Time = "07:00";

        Assert.NotEqual(Fingerprint(Snapshot(TimeOnly(1.0, 0.8, 1.2))), Fingerprint(Snapshot(later)));
    }

    [Fact]
    public void SnapshotsDifferingOnlyInDia_FingerprintDifferently()
    {
        var entries = TimeOnly(1.0, 0.8, 1.2);

        Assert.Distinct(new[] { 3.0, 4.0, (double?)null }.Select(dia =>
            Fingerprint(new TherapySnapshot(dia, 30, null, null, 0, entries, entries))));
    }

    [Fact]
    public void SnapshotsDifferingOnlyInWhetherAnAbsorptionRateIsSet_FingerprintDifferently()
    {
        var entries = TimeOnly(1.0, 0.8, 1.2);

        Assert.NotEqual(
            Fingerprint(new TherapySnapshot(3, 30, null, null, 0, entries, entries)),
            Fingerprint(new TherapySnapshot(3, null, null, null, 0, entries, entries)));
    }

    [Fact]
    public void SnapshotsDifferingInOneOtherSetting_FingerprintDifferently()
    {
        List<ScheduleEntry> fifty = [new() { TimeAsSeconds = 0, Value = 50 }];
        List<ScheduleEntry> ten = [new() { TimeAsSeconds = 0, Value = 10 }];

        Assert.Distinct(new[]
        {
            new TherapySnapshot(3, 30, null, 100, 0, fifty, ten),
            new TherapySnapshot(3, 20, null, 100, 0, fifty, ten),
            new TherapySnapshot(3, 30, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"), 100, 0, fifty, ten),
            new TherapySnapshot(3, 30, null, 110, 0, fifty, ten),
            new TherapySnapshot(3, 30, null, 100, 3_600_000, fifty, ten),
            new TherapySnapshot(3, 30, null, 100, 0, ten, ten),
            new TherapySnapshot(3, 30, null, 100, 0, fifty, fifty),
            new TherapySnapshot(3, 30, null, 100, 0, ten, fifty),
            new TherapySnapshot(3, 30, null, 100, 0, null, ten),
            new TherapySnapshot(3, 30, null, 100, 0, fifty, null),
        }.Select(Fingerprint));
    }

    [Fact]
    public void NoCarbRatioSchedule_TheCarbRatioIsUnknown()
    {
        var snapshot = new TherapySnapshot(3, 30, null, null, 0, TimeOnly(50, 50, 50), null);

        Assert.Null(snapshot.CarbRatioAt(At(12)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ACarbRatioOfZeroOrLess_IsNotSet(double stored)
    {
        var snapshot = new TherapySnapshot(3, 30, null, 100, 0, null, TimeOnly(stored, 10, 10));

        Assert.Null(snapshot.CarbRatioAt(At(3)));
        Assert.Equal(10, snapshot.CarbRatioAt(At(12)));
    }

    [Fact]
    public void TheCarbRatio_IsScaledInverselyByTheCcpPercentage()
    {
        var snapshot = new TherapySnapshot(3, 30, null, 50, 0, null, TimeOnly(10, 10, 10));

        Assert.Equal(20, snapshot.CarbRatioAt(At(12)));
    }

    [Fact]
    public void NoSensitivitySchedule_FindsNoSensitivity()
    {
        var snapshot = new TherapySnapshot(3, 30, null, null, 0, null, TimeOnly(10, 10, 10));

        Assert.Null(snapshot.FindSensitivityAt(At(12)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ASensitivityOfZeroOrLess_IsNotFound(double stored)
    {
        var snapshot = new TherapySnapshot(3, 30, null, 100, 0, TimeOnly(stored, 40, 40), null);

        Assert.Null(snapshot.FindSensitivityAt(At(3)));
        Assert.Equal(40, snapshot.FindSensitivityAt(At(12)));
    }

    [Fact]
    public void TheFoundSensitivity_IsScaledInverselyByTheCcpPercentage()
    {
        var snapshot = new TherapySnapshot(3, 30, null, 50, 0, TimeOnly(40, 40, 40), null);

        Assert.Equal(80, snapshot.FindSensitivityAt(At(12)));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0.0, null)]
    [InlineData(-10.0, null)]
    [InlineData(25.0, 25.0)]
    public void AnAbsorptionRateOfZeroOrLess_IsNotSet(double? given, double? expected)
    {
        Assert.Equal(expected, new TherapySnapshot(3, given, null, null, 0, null, null).CarbsPerHour);
    }
}
