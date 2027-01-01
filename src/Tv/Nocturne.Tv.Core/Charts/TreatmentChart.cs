using System.Globalization;
using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Charts;

/// <summary>A part of the chart that someone can show and hide, in the order of the legend.</summary>
public enum ChartPart
{
    Glucose,
    Basal,
    Iob,
    Cob,
    Bolus,
    Carbs,
    Forecast,
    PumpModes,
    Alarms,
    Changes,
    Overrides,
    Profiles,
    Activities,
}

/// <summary>Where a basal rate came from.</summary>
public enum BasalKind
{
    Scheduled,

    /// <summary>Set by an algorithm or by hand.</summary>
    Temporary,
    ExtendedBolus,
    Suspended,

    /// <summary>Taken from the schedule, because the pump did not report it.</summary>
    Inferred,
    Unknown,
}

/// <summary>An amount at a time, or null where it is not known.</summary>
public readonly record struct ChartValue(DateTimeOffset At, double? Value);

/// <summary>A basal rate, which holds until the next one.</summary>
/// <param name="At">When it began.</param>
/// <param name="Rate">Units an hour, or null when it is not known.</param>
/// <param name="Scheduled">What the schedule says for then, or null when there is none.</param>
/// <param name="Kind">Where it came from.</param>
/// <param name="OnScheduled">Whether an extended bolus adds to the scheduled rate, so that it holds both.</param>
public readonly record struct BasalStep(DateTimeOffset At, double? Rate, double? Scheduled, BasalKind Kind, bool OnScheduled = false);

/// <summary>Insulin or carbs given at once.</summary>
/// <param name="At">When it was given.</param>
/// <param name="Amount">Units or grams.</param>
/// <param name="Automatic">Whether an algorithm gave it.</param>
public readonly record struct Dose(DateTimeOffset At, double Amount, bool Automatic = false);

/// <summary>Something that happened, such as an alarm of the pump or a new sensor.</summary>
/// <param name="At">When it happened.</param>
/// <param name="Label">What it was.</param>
/// <param name="Color">The name the web app has for its color.</param>
public readonly record struct ChartEvent(DateTimeOffset At, string Label, string Color = "");

/// <summary>A time in which something was so, such as a mode of the pump.</summary>
/// <param name="From">When it began.</param>
/// <param name="To">When it ended, or null when it has not.</param>
/// <param name="Label">What was so.</param>
/// <param name="Color">The name the web app has for its color.</param>
public readonly record struct ChartSpan(DateTimeOffset From, DateTimeOffset? To, string Label, string Color);

/// <summary>A target for a time, in mg/dL.</summary>
public readonly record struct TemporaryTarget(DateTimeOffset From, DateTimeOffset? To, double Low, double High);

/// <summary>What the chart of the web app shows besides the glucose. All times are by the clock of the TV.</summary>
public sealed record TreatmentChart
{
    public IReadOnlyList<BasalStep> Basal { get; init; } = [];

    /// <summary>Long-acting insulin.</summary>
    public IReadOnlyList<Dose> BasalInjections { get; init; } = [];

    public IReadOnlyList<ChartValue> Iob { get; init; } = [];
    public IReadOnlyList<ChartValue> Cob { get; init; } = [];
    public IReadOnlyList<Dose> Boluses { get; init; } = [];
    public IReadOnlyList<Dose> Carbs { get; init; } = [];

    /// <summary>Measured from a drop of blood, in mg/dL.</summary>
    public IReadOnlyList<GlucosePoint> FingerSticks { get; init; } = [];

    public IReadOnlyList<ChartSpan> PumpModes { get; init; } = [];
    public IReadOnlyList<ChartSpan> Overrides { get; init; } = [];
    public IReadOnlyList<ChartSpan> Profiles { get; init; } = [];
    public IReadOnlyList<ChartSpan> Activities { get; init; } = [];
    public IReadOnlyList<TemporaryTarget> Targets { get; init; } = [];
    public IReadOnlyList<ChartEvent> Alarms { get; init; } = [];

    /// <summary>A new sensor, infusion site, reservoir or battery.</summary>
    public IReadOnlyList<ChartEvent> Changes { get; init; } = [];

    /// <summary>When the site was asked for it. What went on then is not known to have gone on since.</summary>
    public DateTimeOffset KnownUntil { get; init; } = DateTimeOffset.MaxValue;

    /// <summary>When the pump last told the site what it did, or null when that is not known.</summary>
    public DateTimeOffset? PumpSyncedAt { get; init; }

    /// <summary>What shows until someone chooses: what the web app shows at first.</summary>
    public static bool ShowsAtFirst(ChartPart part) => part is not (ChartPart.Overrides or ChartPart.Profiles or ChartPart.Activities);

    /// <summary>
    /// The parts to name in the legend, without the forecast, which is not of the chart. The usual ones are always there, so that it does not change from hour to hour; the
    /// others only where there is something to show or hide.
    /// </summary>
    public IReadOnlyList<ChartPart> Parts => _parts ??=
    [
        ChartPart.Glucose, ChartPart.Basal, ChartPart.Iob, ChartPart.Cob, ChartPart.Bolus, ChartPart.Carbs,
        .. PumpModes.Count > 0 ? [ChartPart.PumpModes] : Array.Empty<ChartPart>(),
        .. Alarms.Count > 0 ? [ChartPart.Alarms] : Array.Empty<ChartPart>(),
        .. Changes.Count > 0 ? [ChartPart.Changes] : Array.Empty<ChartPart>(),
        .. Overrides.Count + Targets.Count > 0 ? [ChartPart.Overrides] : Array.Empty<ChartPart>(),
        .. Profiles.Count > 0 ? [ChartPart.Profiles] : Array.Empty<ChartPart>(),
        .. Activities.Count > 0 ? [ChartPart.Activities] : Array.Empty<ChartPart>(),
    ];

    private IReadOnlyList<ChartPart>? _parts;

    public static string NameOf(ChartPart part) => part switch
    {
        ChartPart.Iob => "IOB",
        ChartPart.Cob => "COB",
        ChartPart.PumpModes => "Pump mode",
        ChartPart.Profiles => "Profile",
        ChartPart.Activities => "Activity",
        _ => part.ToString(),
    };

    /// <summary>An amount with at most <paramref name="decimals"/> decimals, and none that say nothing.</summary>
    internal static string Number(double amount, int decimals) =>
        amount.ToString(decimals == 0 ? "0" : "0." + new string('#', decimals), CultureInfo.InvariantCulture);
}
