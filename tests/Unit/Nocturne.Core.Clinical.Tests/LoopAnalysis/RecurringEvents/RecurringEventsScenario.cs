using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;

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

    public double Baseline { get; set; } = 120;

    public List<InsulinDose> Doses { get; } = [];

    public List<LoggedCarbs> Carbs { get; } = [];

    public List<long> Rises { get; } = [];

    public List<MillsInterval> Exercise { get; } = [];

    public List<long> SiteChanges { get; } = [];

    public Func<long, double?> IobAt { get; set; } = static _ => null;

    public long Now { get; set; } = long.MaxValue;

    /// <summary>Readings are dropped from <c>[from, to)</c>.</summary>
    public List<MillsInterval> Gaps { get; } = [];

    /// <summary>Time left out of the analysed time, as a mask would.</summary>
    public List<MillsInterval> Masked { get; } = [];

    /// <summary>How meals were logged; null for a range too short to tell, which has no profile.</summary>
    public MealAnnouncementStyle? Style { get; set; } = MealAnnouncementStyle.Announced;

    /// <summary>The instant of local <paramref name="hour"/>:<paramref name="minute"/> on day <paramref name="day"/> of the scenario.</summary>
    public static long Local(int day, int hour, int minute = 0)
    {
        var local = new DateTime(2024, 6, 10 + day, 0, 0, 0).AddHours(hour).AddMinutes(minute);
        return new DateTimeOffset(local, Sydney.GetUtcOffset(local)).ToUnixTimeMilliseconds();
    }

    public long End => Start + Days * Day;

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

    /// <summary>Readings every five minutes from a day before the scenario to a day after it, the last setting that covers each one winning.</summary>
    public List<GlucoseSample> Readings()
    {
        var readings = new List<GlucoseSample>();
        for (var at = Start - Day; at < End + Day; at += 5 * Minute)
        {
            if (Gaps.Any(g => at >= g.Start && at < g.End))
                continue;
            var mgdl = Baseline;
            foreach (var (from, to, value) in _glucose)
                if (at >= from && at < to)
                    mgdl = value((at - from) / Minute);
            readings.Add(new GlucoseSample(at, mgdl));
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
        var analysed = IntervalSet.Of(Start, End).Subtract(IntervalSet.Of(Masked));
        return RecurringEventsCalculator.Calculate(
            inputs, new LoopAnalysisMask(analysed, analysed), Start, End, Style is { } style ? Profile(style) : null);
    }

    public RecurringEventResult Result(RecurringEventKind kind) => Calculate().Events.Single(e => e.Kind == kind);

    /// <summary>A meal announcement profile of <paramref name="style"/>; the detectors read only its style.</summary>
    public static MealAnnouncementProfile Profile(MealAnnouncementStyle style) => new() { Style = style };
}
