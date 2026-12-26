using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// Insulin and carbs on board at an instant, read from the stored treatments and the AID devices,
/// for every endpoint that reports one figure rather than a series.
/// </summary>
public interface IIobCobReader
{
    /// <summary>
    /// Hours of carb intakes read before a reading at one time, and counted at each tick of a series. How long carbs
    /// are on board follows from the absorption rate, the insulin and the meals before them, so this only has to be
    /// longer than that: a meal that is still absorbed after it is cut short.
    /// </summary>
    const int CarbLookbackHours = 24;

    /// <summary>
    /// Hours after a carb intake in which it stands behind a COB of zero, and in which a setting it lacks makes the
    /// COB unknown whether or not it can still be on board.
    /// </summary>
    const int RecentCarbHours = 6;

    /// <summary>
    /// Hours of insulin read before a reading at one time, and before the first tick of a series. The insulin action
    /// time has no upper limit, so this is longer than a profile commonly sets, and a longer one is cut short.
    /// </summary>
    const int InsulinLookbackHours = 24;

    /// <summary>
    /// The treatments that can still be on board at <paramref name="at"/>: boluses and carb intakes dated in the
    /// look-back of each before it and extended ones still running at its start, temp basals that began early
    /// enough to still be running in it, the pump suspensions over the time those temp basals are read
    /// over, and none after it.
    /// </summary>
    Task<IobCobInputs> ReadInputsAsync(long at, CancellationToken ct = default);

    /// <summary>
    /// <see cref="IIobCalculator.CalculateTotalAsync"/> and <see cref="ICobCalculator.CalculateTotalAsync"/>
    /// over <see cref="ReadInputsAsync"/>, whether or not the window holds any treatment, so a device
    /// snapshot alone still gives its totals.
    /// </summary>
    /// <param name="live">Whether <paramref name="at"/> is the present, as a live endpoint reads it:
    /// see <c>DeviceReportedValues</c>. Only a live read is cached.</param>
    /// <param name="at">The instant the totals are read at, in Unix milliseconds.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<IobCobReading> ReadTotalAsync(long at, bool live, CancellationToken ct = default);

    /// <summary>
    /// The live <see cref="ReadTotalAsync"/> calculated at <paramref name="now"/> and never answered from the
    /// cache, so a dose counts on the next read. Every read of one person's current totals uses it; the cached one
    /// is for a read that spans people or many figures. The answer replaces the cached one, unless that one is of a
    /// later instant.
    /// </summary>
    Task<IobCobReading> ReadFreshTotalAsync(long now, CancellationToken ct = default);

    /// <summary>
    /// The totals a device reported that hold at <paramref name="now"/>, as the live <see cref="ReadTotalAsync"/>
    /// prefers them, and the temp basals it reads. For a reader the database hides the pump suspensions and the
    /// therapy settings from, whose calculated total would differ from the owner's: where no device reported a
    /// total it is unknown, never calculated. <see cref="IobCobReading.Inputs"/> holds nothing but the temp basals.
    /// </summary>
    Task<IobCobReading> ReadDeviceTotalsAsync(long now, CancellationToken ct = default);
}

/// <summary>The treatments the totals are calculated from.</summary>
public sealed record IobCobInputs(
    List<Bolus> Boluses, List<TempBasal> TempBasals, List<CarbIntake> CarbIntakes, PumpSuspensions Suspensions)
{
    /// <summary>
    /// Whether insulin that the history clamp hides from the reader could still act, so that no insulin on board is
    /// calculated from <see cref="Boluses"/> and <see cref="TempBasals"/>. Set by the reader for a clamped caller only.
    /// </summary>
    public bool LacksHiddenInsulin { get; init; }

    /// <summary>As <see cref="LacksHiddenInsulin"/>, for carbs on board.</summary>
    public bool LacksHiddenCarbs { get; init; }

    /// <summary>
    /// <paramref name="iob"/>, less what was calculated in it when <see cref="LacksHiddenInsulin"/>: a device's keeps its
    /// own total, and any other is unknown.
    /// </summary>
    public IobResult Whole(IobResult iob) =>
        !LacksHiddenInsulin ? iob
        : iob.ReportedByDevice ? iob.WithoutTreatmentIob()
        : new IobResult();

    /// <summary><paramref name="cob"/>, or null when it was calculated and <see cref="LacksHiddenCarbs"/>.</summary>
    public CobResult? Whole(CobResult? cob) => LacksHiddenCarbs && cob is not { ReportedByDevice: true } ? null : cob;
}

/// <summary>The totals at an instant and the treatments they were calculated from.</summary>
/// <param name="Cob">Null when the COB calculation failed, so a COB failure does not take the IOB
/// with it, or when it is unknown (<see cref="ICobCalculator.CalculateTotalAsync"/>).</param>
/// <remarks>A live reading is shared through the cache: read it, never change it.</remarks>
/// <param name="Iob">The IOB total.</param>
/// <param name="Inputs">The treatments the totals were calculated from.</param>
public sealed record IobCobReading(IobResult Iob, CobResult? Cob, IobCobInputs Inputs)
{
    /// <summary>The instant the totals were read at, in Unix milliseconds. Set by the reader.</summary>
    public long At { get; init; }

    /// <summary>
    /// Whether insulin given or withheld recently, or earlier insulin that still acts, stood behind <see cref="Iob"/>.
    /// Set by the reader: <see cref="Inputs"/> also holds insulin that ended its action long ago.
    /// </summary>
    public bool InsulinInWindow { get; init; }

    /// <summary>
    /// Whether anything stood behind <see cref="Iob"/>: a device total, or insulin in the window, and
    /// the total is known (<see cref="IobResult.Iob"/>). Without it the total is unknown, not zero.
    /// </summary>
    public bool HasIob => Iob.Iob is not null && (Iob.ReportedByDevice || InsulinInWindow);

    /// <summary>
    /// The settings whose absence made <see cref="Iob"/> unknown; null when it is known, or unknown for
    /// <see cref="IobCobInputs.LacksHiddenInsulin"/>. Only a missing insulin action time does (no insulin, or one with no action time), while insulin with no curve
    /// of its own is on board.
    /// </summary>
    public IReadOnlyList<MissingTherapySetting>? IobMissingSettings =>
        Iob.Iob is null && !Inputs.LacksHiddenInsulin ? [MissingTherapySetting.InsulinActionTime] : null;

    /// <summary>
    /// The settings whose absence made <see cref="Cob"/> null; null when it is known, a device's, the
    /// calculation failed, or <see cref="IobCobInputs.LacksHiddenCarbs"/>. Set by the reader from <see cref="ICobCalculator.CalculateTotalAsync"/>.
    /// </summary>
    public IReadOnlyList<MissingTherapySetting>? CobMissingSettings { get; init; }

    /// <summary>
    /// Whether anything stood behind <see cref="Cob"/>: a device total, carbs still on board, or a carb intake of the
    /// last <see cref="IIobCobReader.RecentCarbHours"/>. <see cref="Inputs"/> also holds carbs absorbed long ago.
    /// </summary>
    public bool HasCob => Cob is not null
        && (Cob.ReportedByDevice
            || (Inputs.CarbIntakes.Count > 0 && Cob.Cob > 0)
            || Inputs.CarbIntakes.Any(c => c.Mills >= At - IIobCobReader.RecentCarbHours * 3_600_000L));
}
