using System.Text;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>The fingerprint keys the chart's stored insulin and carbs on board, so a changed setting must change it.</summary>
public class TherapySnapshotFingerprintTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    public static TheoryData<string, TherapySnapshot> Changed => new()
    {
        { "insulin action time", Snapshot(dia: 6) },
        { "no insulin action time", Snapshot(dia: null) },
        { "carb absorption rate", Snapshot(carbsPerHour: 20) },
        { "timezone", Snapshot(utc: true) },
        { "percentage", Snapshot(percentage: 110) },
        { "timeshift", Snapshot(timeshiftMs: 3_600_000) },
        { "sensitivity", Snapshot(sensitivity: [Entry(0, 45)]) },
        { "time of a sensitivity", Snapshot(sensitivity: [Entry(3600, 50)]) },
        { "no sensitivity schedule", Snapshot(sensitivity: []) },
        { "carb ratio", Snapshot(carbRatio: [Entry(0, 12)]) },
        { "sensitivity and carb ratio the other way round", Snapshot(sensitivity: [Entry(0, 10)], carbRatio: [Entry(0, 50)]) },
    };

    [Theory]
    [MemberData(nameof(Changed))]
    public void AChangedSetting_ChangesTheFingerprint(string setting, TherapySnapshot changed)
    {
        Assert.Equal(Fingerprint(Snapshot()), Fingerprint(Snapshot()));
        Assert.True(Fingerprint(Snapshot()) != Fingerprint(changed), setting);
    }

    private static string Fingerprint(TherapySnapshot snapshot)
    {
        var text = new StringBuilder();
        snapshot.AppendFingerprint(text);
        return text.ToString();
    }

    private static ScheduleEntry Entry(int seconds, double value) => new() { TimeAsSeconds = seconds, Value = value };

    private static TherapySnapshot Snapshot(
        double? dia = 5, double? carbsPerHour = 30, bool utc = false, double? percentage = 100, long timeshiftMs = 0,
        ScheduleEntry[]? sensitivity = null, ScheduleEntry[]? carbRatio = null) =>
        new(dia, carbsPerHour, utc ? null : Berlin, percentage, timeshiftMs, sensitivity ?? [Entry(0, 50)], carbRatio ?? [Entry(0, 10)]);
}
