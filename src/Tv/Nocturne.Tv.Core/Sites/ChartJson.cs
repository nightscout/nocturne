using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;

namespace Nocturne.Tv.Core.Sites;

/// <summary>What the chart of the site answers, as far as the TV shows it. Notes are left out: others can read the TV.</summary>
internal sealed record ChartAnswer : IReadFromJson
{
    public ChartAmount[]? IobSeries { get; init; }
    public ChartAmount[]? CobSeries { get; init; }
    public ChartBasal[]? BasalSeries { get; init; }
    public ChartDose[]? BolusMarkers { get; init; }
    public ChartDose[]? CarbMarkers { get; init; }
    public ChartDose[]? BasalInjectionMarkers { get; init; }
    public ChartFingerStick[]? BgCheckMarkers { get; init; }
    public ChartTime[]? PumpModeSpans { get; init; }
    public ChartTime[]? OverrideSpans { get; init; }
    public ChartTime[]? ProfileSpans { get; init; }
    public ChartTime[]? ActivitySpans { get; init; }
    public ChartTarget[]? TemporaryTargetSpans { get; init; }
    public ChartHappening[]? SystemEventMarkers { get; init; }
    public ChartHappening[]? DeviceEventMarkers { get; init; }
    public long? LastPumpSyncMills { get; init; }

    /// <param name="until">When the site was asked, in its milliseconds.</param>
    /// <param name="at">The time by the clock of the TV of one in the milliseconds of the site.</param>
    public TreatmentChart ToChart(long until, Func<long, DateTimeOffset> at)
    {
        DateTimeOffset? End(long? mills) => mills is { } end ? at(end) : null;
        ChartSpan[] Spans(ChartTime[]? spans) => [.. (spans ?? []).Select(s => new ChartSpan(at(s.StartMills), End(s.EndMills), s.Label(), s.Color ?? ""))];
        return new TreatmentChart
        {
            Iob = [.. (IobSeries ?? []).Select(v => new ChartValue(at(v.Timestamp), v.Value))],
            Cob = [.. (CobSeries ?? []).Select(v => new ChartValue(at(v.Timestamp), v.Value))],
            Basal = [.. (BasalSeries ?? []).OrderBy(b => b.Timestamp).Select(b => b.ToStep(at(b.Timestamp)))],
            Boluses = [.. (BolusMarkers ?? []).Select(b => new Dose(at(b.Time), b.Insulin, b.BolusType is "AutomaticBolus" or "Smb"))],
            Carbs = [.. (CarbMarkers ?? []).Select(c => new Dose(at(c.Time), c.Carbs))],
            BasalInjections = [.. (BasalInjectionMarkers ?? []).Select(b => new Dose(at(b.Time), b.Units))],
            FingerSticks = [.. (BgCheckMarkers ?? []).Select(b => new GlucosePoint(at(b.Time), b.Glucose))],
            PumpModes = Spans(PumpModeSpans),
            Overrides = Spans(OverrideSpans),
            Profiles = Spans(ProfileSpans),
            Activities = Spans(ActivitySpans),
            Targets = [.. (TemporaryTargetSpans ?? []).Select(t => new TemporaryTarget(at(t.StartMills), End(t.EndMills), t.Low, t.High))],
            Alarms = [.. (SystemEventMarkers ?? []).Select(e => new ChartEvent(at(e.Time), e.EventType ?? "Alarm", e.Color ?? ""))],
            Changes =
            [
                .. (DeviceEventMarkers ?? []).Select(e => new ChartEvent(
                    at(e.Time), e.Renewal == "PumpBattery" ? "Battery" : e.Renewal ?? e.EventType ?? "Device", e.Color ?? "")),
            ],
            PumpSyncedAt = End(LastPumpSyncMills),
            KnownUntil = at(until),
        };
    }
}

internal sealed record ChartAmount : IReadFromJson
{
    public long Timestamp { get; init; }
    public double? Value { get; init; }
}

internal record ChartRate : IReadFromJson
{
    public double? Rate { get; init; }
    public double? ExtendedBolusRate { get; init; }
    public string? Origin { get; init; }

    public BasalStep ToStep(DateTimeOffset at, double? scheduled) => new(at, Rate, scheduled, Origin switch
    {
        "Algorithm" or "Manual" => BasalKind.Temporary,
        "ExtendedBolus" => BasalKind.ExtendedBolus,
        "Suspended" => BasalKind.Suspended,
        "Inferred" => BasalKind.Inferred,
        "Unknown" => BasalKind.Unknown,
        _ => BasalKind.Scheduled,
    }, ExtendedBolusRate is not null);
}

internal sealed record ChartBasal : ChartRate
{
    public long Timestamp { get; init; }
    public double? ScheduledRate { get; init; }

    /// <summary>How to draw it when its amount is counted with a bolus.</summary>
    public ChartRate? Drawn { get; init; }

    public BasalStep ToStep(DateTimeOffset at) => (Drawn ?? this).ToStep(at, ScheduledRate);
}

internal sealed record ChartDose : IReadFromJson
{
    public long Time { get; init; }
    public double Insulin { get; init; }
    public double Carbs { get; init; }
    public double Units { get; init; }
    public string? BolusType { get; init; }
}

internal sealed record ChartFingerStick : IReadFromJson
{
    public long Time { get; init; }
    public double Glucose { get; init; }
}

internal sealed record ChartTime : IReadFromJson
{
    public long StartMills { get; init; }
    public long? EndMills { get; init; }
    public string? State { get; init; }
    public string? Kind { get; init; }
    public string? Category { get; init; }
    public string? Color { get; init; }

    /// <summary>The state in the words of the web app. One of a profile or an override is what someone named it.</summary>
    public string Label() => Kind == "Sleep" ? "Sleep"
        : Category is "Exercise" or "Illness" or "Travel" ? Category
        : State == "EaseOff" ? "Ease off"
        : State ?? "";
}

internal sealed record ChartTarget : IReadFromJson
{
    public long StartMills { get; init; }
    public long? EndMills { get; init; }
    public double Low { get; init; }
    public double High { get; init; }
}

internal sealed record ChartHappening : IReadFromJson
{
    public long Time { get; init; }
    public string? EventType { get; init; }
    public string? Renewal { get; init; }
    public string? Color { get; init; }
}
