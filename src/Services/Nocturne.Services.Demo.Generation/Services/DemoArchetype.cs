using Nocturne.Services.Demo.Configuration;

namespace Nocturne.Services.Demo.Services;

/// <summary>How a demo person takes their insulin.</summary>
public enum DemoTherapy
{
    /// <summary>A pump a loop drives: temp basals, automatic boluses and an uploaded loop status.</summary>
    Loop,

    /// <summary>A pump the person drives: meal boluses, and the day's planned temp basals set by hand.</summary>
    Pump,

    /// <summary>Injections: meal and correction boluses only.</summary>
    Mdi,
}

/// <summary>What a demo person's data must show whenever someone looks.</summary>
[Flags]
public enum DemoBehaviour
{
    /// <summary>Nothing beyond the person's therapy and scenarios.</summary>
    None = 0,

    /// <summary>The person keeps their glucose in range: highs and lows are pulled back toward it (<see cref="DemoArchetype.Settle"/>).</summary>
    InRange = 1,

    /// <summary>The sensor stops reporting <see cref="DemoArchetype.SignalLostLag"/> before the end of the seeded range.</summary>
    SensorQuiet = 2,

    /// <summary>A low every night (<see cref="DemoArchetype.NightLowOn"/>).</summary>
    DailyLow = 4,

    /// <summary>
    /// The person eats fast food, doses for it late and for the food alone, and corrects only a clear high or at
    /// bedtime, so glucose climbs fast after each meal, comes down over the hours the insulin acts, and spends
    /// most of the day above range. The generator reads the habits from <see cref="DemoArchetype"/>'s
    /// <c>RunsHigh</c> members.
    /// </summary>
    RunsHigh = 8,
}

/// <summary>One night's low of a <see cref="DemoBehaviour.DailyLow"/> person.</summary>
/// <param name="NadirAt">The local time glucose reaches <paramref name="NadirMgdl"/>.</param>
/// <param name="HoldSteps">The five-minute steps glucose stays near the nadir before it recovers.</param>
/// <param name="Curve">The power of the fall's curve; a higher one comes down sooner and nears the nadir more slowly.</param>
public sealed record DemoNightLow(DateTime NadirAt, double NadirMgdl, int HoldSteps, double Curve)
{
    /// <summary>The steps before <see cref="NadirAt"/> the fall may start.</summary>
    public const int FallSteps = 24;

    /// <summary>The steps after the hold over which glucose is let back up.</summary>
    public const int RecoverySteps = 4;

    private const double FallFromAboveNadirMgdl = 170;

    private const double RecoveryMgdlPerStep = 7;

    /// <summary>The fastest glucose falls into the low, per step.</summary>
    public const double MaxFallMgdlPerStep = 12;

    /// <summary>
    /// The highest glucose may be <paramref name="stepsFromNadir"/> steps from the nadir (negative before it), or
    /// null outside the low.
    /// </summary>
    public double? CeilingAt(double stepsFromNadir) => stepsFromNadir switch
    {
        < -FallSteps => null,
        < 0 => NadirMgdl + FallFromAboveNadirMgdl * Math.Pow(-stepsFromNadir / FallSteps, Curve),
        _ when stepsFromNadir <= HoldSteps => NadirMgdl,
        _ when stepsFromNadir <= HoldSteps + RecoverySteps => NadirMgdl + RecoveryMgdlPerStep * (stepsFromNadir - HoldSteps),
        _ => null,
    };
}

/// <summary>
/// One demo person: the seed, the weights of the day scenarios, the therapy, the therapy settings and the
/// behaviour that make the person what their name says. The generator reads everything person-specific from here.
/// </summary>
/// <param name="Key">The <see cref="Nocturne.Core.Models.Demo.DemoClinicPerson.Key"/> of the person.</param>
/// <param name="Scenarios">How often each day scenario falls; a weight of zero never does.</param>
/// <param name="MealBolusShare">The share of the bolus calculator's meal dose the person takes.</param>
public sealed record DemoArchetype(
    string Key,
    int Seed,
    IReadOnlyList<(DayScenario Scenario, int Weight)> Scenarios,
    DemoTherapy Therapy,
    DemoBehaviour Behaviour,
    double BasalRate,
    double CarbRatio,
    double InsulinSensitivityFactor,
    double MealBolusShare = 1.0)
{
    /// <summary>The gap a <see cref="DemoBehaviour.SensorQuiet"/> person's last reading keeps from the end of the range.</summary>
    public static readonly TimeSpan SignalLostLag = TimeSpan.FromMinutes(150);

    /// <summary>The local time every night low of a <see cref="DemoBehaviour.DailyLow"/> person reaches its nadir.</summary>
    public static readonly TimeSpan NightLowNadirAt = new(3, 0, 0);

    private const double CorrectedAboveMgdl = 160;

    private const double KeptAboveMgdl = 85;

    /// <summary>Where the kidneys start to clear glucose, for a person who does not keep in range.</summary>
    private const double ClearedAboveMgdl = 260;

    /// <summary>Where the body's own response to a low starts, for a person who does not keep in range.</summary>
    private const double CounteredBelowMgdl = 58;

    /// <summary>How long after starting to eat a <see cref="DemoBehaviour.RunsHigh"/> person doses, in minutes: from, and up to.</summary>
    public static readonly (int From, int To) RunsHighBolusDelayMinutes = (10, 35);

    /// <summary>
    /// The most glucose rises in a step for anyone who does not run high: 10 mg/dL in five minutes, so two readings
    /// five minutes apart, with the sensor's noise (<see cref="DemoDataGenerator.SensorNoiseLimitMgdl"/>) at its
    /// worst, differ by 14 mg/dL, under the rate beyond which CGM clients show a double up arrow
    /// (<see cref="Nocturne.Core.Constants.GlucoseConstants.DoubleArrowMgdlPerMinute"/>). Only a <see cref="DemoBehaviour.RunsHigh"/> person climbs faster. Falls keep
    /// <see cref="DemoDataGenerator.MaxStepMgdl"/>.
    /// </summary>
    public const double SteadyMaxRiseMgdl = 10;

    /// <summary>The most this person's glucose rises in a step: <see cref="DemoDataGenerator.MaxStepMgdl"/> for a person who runs high, else <see cref="SteadyMaxRiseMgdl"/>.</summary>
    public double MaxRiseMgdl => Behaviour.HasFlag(DemoBehaviour.RunsHigh) ? DemoDataGenerator.MaxStepMgdl : SteadyMaxRiseMgdl;

    /// <summary>The least glycemic index of a <see cref="DemoBehaviour.RunsHigh"/> person's meals: fast food, fast rise.</summary>
    public const double RunsHighGlycemicIndex = 2.0;

    /// <summary>Added to the day's dawn phenomenon for a <see cref="DemoBehaviour.RunsHigh"/> person.</summary>
    public const double RunsHighDawnStrength = 0.6;

    /// <summary>The glucose above which a <see cref="DemoBehaviour.RunsHigh"/> person corrects, when they notice.</summary>
    public const double RunsHighCorrectsAboveMgdl = 290;

    /// <summary>The chance, each five minutes awake above <see cref="RunsHighCorrectsAboveMgdl"/>, that they do.</summary>
    public const double RunsHighCorrectionChance = 0.03;

    /// <summary>The chance a <see cref="DemoBehaviour.RunsHigh"/> person checks before bed and corrects a high.</summary>
    public const double RunsHighBedtimeCheckChance = 0.6;

    /// <summary>The glucose above which the bedtime check corrects, and the glucose it doses for.</summary>
    public static readonly (double Above, double Target) RunsHighBedtimeCorrectionMgdl = (190, 165);

    /// <summary>Whether the person wears a pump, so has pump changes and a pump mode.</summary>
    public bool HasPump => Therapy != DemoTherapy.Mdi;

    /// <summary>Whether a loop drives the pump, so there is an automatic pump mode, overrides and a loop status.</summary>
    public bool RunsLoop => Therapy == DemoTherapy.Loop;

    /// <summary>The simulation of <paramref name="days"/> days this person's seed runs.</summary>
    public DemoModeConfiguration ConfigurationFor(int days) => new()
    {
        BackfillDays = days,
        RandomSeed = Seed,
        Archetype = this,
        BasalRate = BasalRate,
        CarbRatio = CarbRatio,
        InsulinSensitivityFactor = InsulinSensitivityFactor,
    };

    /// <summary>
    /// What the loop is doing at <paramref name="localTime"/> of a range that ends at <paramref name="end"/> (local):
    /// the sensor gone quiet, or for a looping person the loop's own interruptions, or no loop at all.
    /// </summary>
    public DemoLoopState StateAt(DateTime localTime, DateTime end)
    {
        if (Behaviour.HasFlag(DemoBehaviour.SensorQuiet) && localTime >= end - SignalLostLag)
            return DemoLoopState.SignalLost;

        return RunsLoop ? DemoLoopInterruptions.StateAt(localTime, end, this) : DemoLoopState.NoLoop;
    }

    /// <summary>
    /// <paramref name="glucose"/> after the step's pull back toward where the person keeps it: a person in range
    /// corrects a high and eats before a low, and anyone's body clears a very high glucose and answers a low. The
    /// pull grows with the distance, so glucose near a bound still moves with the simulation's noise.
    /// </summary>
    public double Settle(double glucose)
    {
        var (floor, ceiling, clearance) = Behaviour.HasFlag(DemoBehaviour.InRange)
            ? (KeptAboveMgdl, CorrectedAboveMgdl, 0.15)
            : (CounteredBelowMgdl, ClearedAboveMgdl, 0.03);

        if (glucose > ceiling)
            return glucose - (glucose - ceiling) * clearance;

        var below = floor - glucose;
        return below > 0 ? glucose + Math.Min(below * below / 20, below * 0.6) : glucose;
    }

    /// <summary>
    /// The low of the night that ends on <paramref name="localDay"/>, for a <see cref="DemoBehaviour.DailyLow"/>
    /// person; null for anyone else. Its depth, length and curve are drawn from the date, so a continued
    /// timeline plans the night the seed did. Every night is at its nadir for the four readings from
    /// <see cref="NightLowNadirAt"/>, so any 24 hours hold those four below 70 mg/dL: over 1% of a day once the
    /// figure is rounded to a decimal, which three readings are not.
    /// </summary>
    public DemoNightLow? NightLowOn(DateTime localDay)
    {
        if (!Behaviour.HasFlag(DemoBehaviour.DailyLow))
            return null;

        var rng = DayScenarios.RngFor(localDay, "night-low", this);
        return new DemoNightLow(
            localDay.Date + NightLowNadirAt,
            57 + rng.Next(0, 7),
            3 + rng.Next(0, 2),
            1.15 + rng.NextDouble() * 0.35);
    }
}

/// <summary>The archetype of each person of the demo clinic, one row each.</summary>
public static class DemoArchetypes
{
    private static readonly (DayScenario, int)[] SteadyDays =
        [(DayScenario.Normal, 70), (DayScenario.Exercise, 20), (DayScenario.StressDay, 10)];

    private static readonly (DayScenario, int)[] HighDays =
        [(DayScenario.HighDay, 70), (DayScenario.StressDay, 15), (DayScenario.SickDay, 15)];

    private static readonly (DayScenario, int)[] UnevenDays =
        [(DayScenario.Normal, 60), (DayScenario.StressDay, 20), (DayScenario.PoorSleep, 20)];

    public static readonly IReadOnlyList<DemoArchetype> All =
    [
        new("john", 11, SteadyDays, DemoTherapy.Loop, DemoBehaviour.InRange, 1.0, 10, 40),
        new("katie", 12, SteadyDays, DemoTherapy.Pump, DemoBehaviour.InRange | DemoBehaviour.SensorQuiet, 0.9, 11, 45),
        new("lena", 13, SteadyDays, DemoTherapy.Loop, DemoBehaviour.InRange | DemoBehaviour.DailyLow, 0.55, 15, 70),
        new("tom", 14, HighDays, DemoTherapy.Pump, DemoBehaviour.None, 1.1, 9, 35, MealBolusShare: 0.7),
        new("rory", 15, UnevenDays, DemoTherapy.Mdi, DemoBehaviour.RunsHigh, 0.6, 15, 50, MealBolusShare: 0.82),
        new("paula", 16, SteadyDays, DemoTherapy.Pump, DemoBehaviour.InRange, 0.95, 10, 42),
        new("liam", 17, SteadyDays, DemoTherapy.Loop, DemoBehaviour.InRange, 0.5, 16, 75),
        new("maddie", 18, SteadyDays, DemoTherapy.Mdi, DemoBehaviour.InRange, 0.7, 13, 60),
        new("sam", 19, SteadyDays, DemoTherapy.Loop, DemoBehaviour.InRange, 0.8, 12, 50),
        new("gus", 20, SteadyDays, DemoTherapy.Loop, DemoBehaviour.InRange, 1.2, 9, 38),
    ];

    /// <summary>The archetype of the person with <paramref name="key"/>; null for a key the clinic does not hold.</summary>
    public static DemoArchetype? Find(string key) => All.FirstOrDefault(a => a.Key == key);
}
