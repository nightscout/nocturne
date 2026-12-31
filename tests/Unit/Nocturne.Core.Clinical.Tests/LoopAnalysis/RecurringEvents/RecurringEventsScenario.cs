using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis.RecurringEvents;

/// <summary>
/// Hand-built series for the Recurring events detectors: a June week in Sydney (UTC+10, no DST), so
/// every clock time a rule reads is a local one, with glucose at 120 mg/dL every five minutes except
/// where a test sets it.
/// </summary>
internal sealed class RecurringEventsScenario
{
    public static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
    public const long Minute = 60_000;
    public const long Hour = 60 * Minute;
    public const long Day = 24 * Hour;

    /// <summary>Local midnight starting Monday 10 June 2024.</summary>
    public static readonly long Start = Local(0, 0);

    private readonly List<(long From, long To, Func<long, double> Mgdl)> _glucose = [];

    public int Days { get; set; } = 3;

    /// <summary>The local date the scenario starts on; June has no daylight saving in Sydney.</summary>
    public DateTime FirstDay { get; init; } = new(2024, 6, 10);

    public double Baseline { get; set; } = 120;

    public List<InsulinDose> Doses { get; } = [];

    public List<LoggedCarbs> Carbs { get; } = [];

    public List<long> Rises { get; } = [];

    public List<MillsInterval> Exercise { get; } = [];

    /// <summary>Open-loop time, which the default filters leave out of the analysed time (<see cref="LoopAnalysisMask.Build"/>).</summary>
    public List<MillsInterval> OpenLoop { get; } = [];

    /// <summary>A history-clamped caller's visible edge (<see cref="RecurringEventsCalculator.Readable"/>).</summary>
    public long? HistoryVisibleFrom { get; set; }

    public List<long> SiteChanges { get; } = [];

    public Func<long, double?> IobAt { get; set; } = static _ => null;

    public long Now { get; set; } = long.MaxValue;

    /// <summary>Readings are dropped from <c>[from, to)</c>.</summary>
    public List<MillsInterval> Gaps { get; } = [];

    /// <summary>When the sensor starts to send every minute.</summary>
    public long EveryMinuteFrom { get; init; } = long.MaxValue;

    /// <summary>Time left out of the analysed time, as a mask would.</summary>
    public List<MillsInterval> Masked { get; } = [];

    /// <summary>How meals were logged; null for a range under a day, too short to tell.</summary>
    public MealAnnouncementStyle? Style { get; set; } = MealAnnouncementStyle.Announced;

    /// <summary>No profile at all, as for a range with no analysed time.</summary>
    public bool NoProfile { get; set; }

    /// <summary>The instant of local <paramref name="hour"/>:<paramref name="minute"/> on day <paramref name="day"/> of a June scenario.</summary>
    public static long Local(int day, int hour, int minute = 0) => LocalOn(new DateTime(2024, 6, 10).AddDays(day), hour, minute);

    /// <summary>The instant of local <paramref name="hour"/>:<paramref name="minute"/> on day <paramref name="day"/> of this scenario.</summary>
    public long At(int day, int hour, int minute = 0) => LocalOn(FirstDay.AddDays(day), hour, minute);

    /// <summary>The instant a Sydney clock shows <paramref name="hour"/>:<paramref name="minute"/> on <paramref name="date"/>; a time a clock skips does not exist.</summary>
    public static long LocalOn(DateTime date, int hour, int minute = 0)
    {
        var local = date.Date.AddHours(hour).AddMinutes(minute);
        return new DateTimeOffset(local, Sydney.GetUtcOffset(local)).ToUnixTimeMilliseconds();
    }

    public long From => At(0, 0);

    public long End => At(Days, 0);

    /// <summary>Glucose at <paramref name="mgdl"/> over <c>[from, to)</c>.</summary>
    public RecurringEventsScenario Glucose(long from, long to, double mgdl) => Glucose(from, to, _ => mgdl);

    /// <summary>Glucose over <c>[from, to)</c>, valued by the minutes since <paramref name="from"/>.</summary>
    public RecurringEventsScenario Glucose(long from, long to, Func<long, double> mgdlAtMinute)
    {
        _glucose.Add((from, to, mgdlAtMinute));
        return this;
    }

    /// <summary>A straight line from <paramref name="fromMgdl"/> at <paramref name="from"/> to <paramref name="toMgdl"/> at <paramref name="to"/>, held there until <paramref name="holdUntil"/>.</summary>
    public RecurringEventsScenario Ramp(long from, long to, double fromMgdl, double toMgdl, long? holdUntil = null)
    {
        var minutes = (to - from) / (double)Minute;
        Glucose(from, to, m => fromMgdl + (toMgdl - fromMgdl) * m / minutes);
        if (holdUntil is { } end)
            Glucose(to, end, toMgdl);
        return this;
    }

    public RecurringEventsScenario Bolus(long at, double units) => Dose(at, units, automatic: false);

    public RecurringEventsScenario AutomaticBolus(long at, double units) => Dose(at, units, automatic: true);

    private RecurringEventsScenario Dose(long at, double units, bool automatic)
    {
        Doses.Add(new InsulinDose(at, units, automatic));
        return this;
    }

    public RecurringEventsScenario Meal(long at, double grams, double? fat = null, double? protein = null)
    {
        Carbs.Add(new LoggedCarbs(at, grams, fat, protein));
        return this;
    }

    public RecurringEventsScenario Rise(long at)
    {
        Rises.Add(at);
        return this;
    }

    /// <summary>Times whose reading was measured, whatever its value.</summary>
    public HashSet<long> Measured { get; } = [];

    /// <summary>A sensor of 40 to 400, whose stand-ins are 39 and 401.</summary>
    private SensorRangeSide? StandIn(long at, double mgdl) =>
        Measured.Contains(at) ? null : mgdl <= 39 ? SensorRangeSide.Below : mgdl >= 401 ? SensorRangeSide.Above : null;

    /// <summary>
    /// Readings every five minutes, or from <see cref="EveryMinuteFrom"/> every minute, from a day before the scenario to a
    /// day after it, the last setting that covers each one winning.
    /// </summary>
    public List<GlucoseSample> Readings()
    {
        var readings = new List<GlucoseSample>();
        for (var at = From - Day; at < End + Day; at += at >= EveryMinuteFrom ? Minute : 5 * Minute)
        {
            if (Gaps.Any(g => at >= g.Start && at < g.End))
                continue;
            var mgdl = Baseline;
            foreach (var (from, to, value) in _glucose)
                if (at >= from && at < to)
                    mgdl = value((at - from) / Minute);
            readings.Add(new GlucoseSample(at, mgdl, StandIn(at, mgdl)));
        }
        return readings;
    }

    public RecurringEventsRange Calculate()
    {
        var inputs = new RecurringEventsInputs
        {
            Zone = Sydney,
            Glucose = Readings(),
            Doses = Doses,
            Carbs = Carbs,
            Rises = Rises,
            Exercise = Exercise,
            SiteChanges = SiteChanges,
            IobAt = IobAt,
            Now = Now,
        };
        var filtered = LoopAnalysisMask.Build(new LoopAnalysisMasks(), From, End, Sydney, new LoopAnalysisMaskSources { OpenLoop = OpenLoop });
        var analysed = filtered.Analysed.Subtract(IntervalSet.Of(Masked));
        var mask = RecurringEventsCalculator.Readable(new LoopAnalysisMask(analysed, analysed), HistoryVisibleFrom);
        return RecurringEventsCalculator.Calculate(
            inputs, mask, From, End, NoProfile ? null : Profile(Style));
    }

    public RecurringEventResult Result(RecurringEventKind kind) => Calculate().Events.Single(e => e.Kind == kind);

    /// <summary>A meal announcement profile of <paramref name="style"/>; the detectors read only its style.</summary>
    public static MealAnnouncementProfile Profile(MealAnnouncementStyle? style) => new() { Style = style };
}
