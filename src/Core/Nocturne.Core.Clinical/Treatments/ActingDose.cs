namespace Nocturne.Core.Clinical.Treatments;

/// <summary>Insulin given at one time, or withheld when <paramref name="Units"/> is negative.</summary>
/// <param name="Mills">When it was given, in Unix milliseconds.</param>
/// <param name="Units">The insulin; not a number when the record holds an amount no pump gives (<see cref="OfUnknownUnits"/>).</param>
/// <param name="Dia">The hours its curve runs for; null when none is set.</param>
/// <param name="Peak">The peak of its own curve in minutes; 0 for insulin on the profile's curve.</param>
internal readonly record struct ActingDose(long Mills, double Units, double? Dia, int Peak)
{
    private const long JoinedMills = 5 * 60_000;

    /// <summary>Insulin of an unknown amount that acts until <paramref name="actsUntil"/>, or without an end when that is null.</summary>
    public static ActingDose OfUnknownUnits(long mills, double? actsUntil) =>
        new(mills, double.NaN, (actsUntil - mills) / 3_600_000.0, 0);

    /// <summary>Whether the amount is unknown and the insulin can still act at <paramref name="time"/>.</summary>
    public bool IsUnknownAt(long time) => double.IsNaN(Units) && !(time >= Mills + Dia * 3_600_000.0);

    /// <summary><paramref name="doses"/> with those on one curve within the same five minutes joined at their middle.</summary>
    public static List<ActingDose> Joined(IEnumerable<ActingDose> doses)
    {
        var joined = new Dictionary<(long Step, double? Dia, int Peak), (double Units, double Weight, double Offset)>();
        var unknown = new List<ActingDose>();
        foreach (var dose in doses)
        {
            if (double.IsNaN(dose.Units))
            {
                unknown.Add(dose);
                continue;
            }

            var step = dose.Mills / JoinedMills;
            var key = (step, dose.Dia, dose.Peak);
            var (units, weight, offset) = joined.GetValueOrDefault(key);
            var size = Math.Abs(dose.Units);
            joined[key] = (units + dose.Units, weight + size, offset + size * (dose.Mills - step * JoinedMills));
        }

        return
        [
            .. unknown,
            .. joined.Select(j => new ActingDose(
                j.Key.Step * JoinedMills + (j.Value.Weight > 0 ? (long)(j.Value.Offset / j.Value.Weight) : 0),
                j.Value.Units, j.Key.Dia, j.Key.Peak)),
        ];
    }
}
