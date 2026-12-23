using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// When a bolus gives its insulin: <paramref name="AtStart"/> units at once, then <paramref name="Extended"/>
/// units at a constant rate over <paramref name="ExtendedMs"/>. Every sum of insulin still acting reads a bolus
/// through this.
/// </summary>
/// <param name="StartMills">When the bolus starts, in Unix milliseconds.</param>
/// <param name="AtStart">The units given at once.</param>
/// <param name="Extended">The units given over time after the start.</param>
/// <param name="ExtendedMs">How long the extended units take, in milliseconds; 0 without any.</param>
/// <param name="ShapeUnknown">
/// Whether this is an extended bolus whose parts or length are not known, so that all of it reads as given at once.
/// </param>
public readonly record struct BolusDelivery(
    long StartMills, double AtStart, double Extended, long ExtendedMs, bool ShapeUnknown)
{
    public long EndMills => StartMills + ExtendedMs;

    /// <summary>
    /// When the last insulin of <paramref name="bolus"/> was given at the latest, which for one whose length is not
    /// known is <see cref="Bolus.MaxExtendedDuration"/> after its start.
    /// </summary>
    public static long LatestEnd(Bolus bolus)
    {
        var delivery = Of(bolus);
        if (!delivery.ShapeUnknown)
            return delivery.EndMills;
        var longest = Bolus.MaxExtendedDuration.TotalMinutes;
        var minutes = bolus.Duration is > 0 and var known && known <= longest ? known : longest;
        return delivery.StartMills + (long)(minutes * 60_000);
    }

    /// <summary>
    /// <paramref name="bolus"/> with only what it had given by <paramref name="until"/>, when its extended part still
    /// ran then; else the bolus itself.
    /// </summary>
    public static Bolus GivenBy(Bolus bolus, long until)
    {
        var delivery = Of(bolus);
        if (delivery.ExtendedMs == 0 || delivery.EndMills <= until)
            return bolus;

        var ranFor = Math.Max(0, until - delivery.StartMills);
        return bolus.StoppedAfter(
            delivery.AtStart + delivery.Extended * ranFor / delivery.ExtendedMs, ranFor / 60_000.0);
    }

    /// <remarks>
    /// Only <see cref="Bolus.BolusType"/> makes a bolus extended. Nightscout's Combo Bolus has a duration and no
    /// type, and its insulin is the part given at once.
    /// </remarks>
    public static BolusDelivery Of(Bolus bolus)
    {
        var insulin = Math.Max(bolus.Insulin, 0);
        var whole = new BolusDelivery(bolus.Mills, insulin, 0, 0, false);
        if (insulin <= 0 || bolus.BolusType is not (BolusType.Square or BolusType.Dual))
            return whole;

        if ((bolus.BolusType is BolusType.Square ? 0 : bolus.ImmediateInsulin) is not (>= 0 and var atStart))
            return whole with { ShapeUnknown = true };

        var extended = insulin - atStart;
        if (extended <= 0)
            return whole;
        if (bolus.Duration is not > 0 || bolus.Duration > Bolus.MaxExtendedDuration.TotalMinutes)
            return whole with { ShapeUnknown = true };

        return new BolusDelivery(
            bolus.Mills, atStart, extended, Math.Max(1, (long)Math.Round(bolus.Duration.Value * 60_000)), false);
    }

    /// <summary>
    /// The units given up to <paramref name="until"/> and when: the part given at once, then the extended part in
    /// chunks of <see cref="IobCalculator.DELIVERY_CHUNK_MS"/>, the last one partial.
    /// </summary>
    public IEnumerable<(long Mills, double Units)> Steps(long until)
    {
        if (AtStart > 0 && StartMills <= until)
            yield return (StartMills, AtStart);

        var end = Math.Min(EndMills, until);
        for (var start = StartMills; start < end; start += IobCalculator.DELIVERY_CHUNK_MS)
            yield return (start, Extended * (Math.Min(start + IobCalculator.DELIVERY_CHUNK_MS, end) - start) / ExtendedMs);
    }
}
