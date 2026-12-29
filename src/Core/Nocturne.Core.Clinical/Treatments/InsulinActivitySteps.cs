namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// The insulin activity behind the carb delay of <see cref="CobCalculator"/>, for a window with so many records that
/// it cannot be summed twice for each carb intake: it is summed once for each step of time, and read between two steps
/// on the line from one to the next.
/// </summary>
/// <param name="deliveredUntil">Where delivery stops; no insulin starts to act after it.</param>
internal sealed class InsulinActivitySteps(long deliveredUntil)
{
    /// <summary>
    /// Carb intakes times insulin records. A loop has about 200 insulin records in a window, and 10 carb intakes, or
    /// 40 when an app splits a meal into many, so it stays below and is summed for each intake.
    /// </summary>
    private const long SummedForEachIntake = 20_000;

    private const long StepMills = 15 * 60_000;

    /// <summary>Longer than any device reports a value of its own past the time it is read at.</summary>
    private const long SettledAfterMills = 60 * 60_000;

    private readonly Dictionary<long, CobCalculator.InsulinActivity> _held = [];
    private long _endedAt = long.MaxValue;

    public static bool AreNeeded(int carbIntakes, int? boluses, int? tempBasals) =>
        (long)carbIntakes * ((boluses ?? 0) + (tempBasals ?? 0)) > SummedForEachIntake;

    public CobCalculator.InsulinActivity At(long mills, Func<long, CobCalculator.InsulinActivity> sum)
    {
        var read = AtAsync(mills, at => Task.FromResult(sum(at)));
        return read.GetAwaiter().GetResult();
    }

    public async Task<CobCalculator.InsulinActivity> AtAsync(long mills, Func<long, Task<CobCalculator.InsulinActivity>> sum)
    {
        var step = Math.DivRem(mills, StepMills, out var past);
        var before = await StepAsync(step, sum);
        if (past == 0)
            return before;

        var after = await StepAsync(step + 1, sum);
        var share = past / (double)StepMills;
        return new CobCalculator.InsulinActivity(
            before.IobKnown && after.IobKnown, before.Value * (1 - share) + after.Value * share);
    }

    private async Task<CobCalculator.InsulinActivity> StepAsync(long step, Func<long, Task<CobCalculator.InsulinActivity>> sum)
    {
        // Once all insulin has stopped acting it stays so, however long the carbs last.
        step = Math.Min(step, _endedAt);
        if (_held.TryGetValue(step, out var held))
            return held;

        var activity = await sum(step * StepMills);
        if (activity is { IobKnown: true, Value: 0 } && step * StepMills > deliveredUntil + SettledAfterMills)
            _endedAt = step;
        return _held[step] = activity;
    }
}
