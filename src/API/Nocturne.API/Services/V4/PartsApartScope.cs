using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The stored parts of an upload that a client holds apart from its dose: carbs without their bolus, a calculation
/// without its bolus and carbs, or carbs with their calculation.
/// </summary>
/// <param name="Carbs">The carbs, or none for a calculation alone.</param>
/// <param name="Calculation">The calculation served with the carbs, or alone. A write that has one writes it over this row.</param>
/// <param name="BolusHidden">
/// Whether the bolus is in the group of the parts, where reads show another source's copy of it. The calculation is then
/// that bolus's, and stays when the carbs go.
/// </param>
internal sealed record PartsApart(CarbIntake? Carbs, BolusCalculation? Calculation, bool BolusHidden = false)
{
    /// <summary>The calculation that a delete of the parts, or a write without one, takes with it.</summary>
    public BolusCalculation? OwnCalculation => BolusHidden ? null : Calculation;

    /// <summary>
    /// The carbs of a calculation alone that are stored with the dose it was sent with: a document that names as many has
    /// brought no more of them. None when they are the calculation's own, or when insulin added to it has carbs already.
    /// </summary>
    public double? StatesCarbs { get; init; }

    /// <summary>The row the client names the parts by.</summary>
    public Guid Id => Carbs?.Id ?? Calculation!.Id;

    public Guid? CorrelationId => Carbs is not null ? Carbs.CorrelationId : Calculation!.CorrelationId;
}

/// <summary>
/// The <see cref="PartsApart"/> that the treatments of a write under way name by the id of their record, by the id each
/// treatment is written under. They hold the legacy id of a dose they were sent with, and a client that holds them apart
/// from it does not name it: the write reaches their rows, and nothing else under that legacy id. They keep the legacy
/// id, by which their source sends the upload again. Ambient, as a store above the decomposer resolves the ids.
/// </summary>
internal static class PartsApartScope
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, PartsApart>?> Current = new();

    /// <summary>Names <paramref name="parts"/> until the scope is disposed.</summary>
    public static IDisposable Open(IReadOnlyDictionary<string, PartsApart> parts)
    {
        var prior = Current.Value;
        Current.Value = parts;
        return new Closer(prior);
    }

    /// <summary>The parts the treatment <paramref name="id"/> names, or <c>null</c>.</summary>
    public static PartsApart? Of(string? id) => id is null ? null : Current.Value?.GetValueOrDefault(id);

    /// <summary>Whether a treatment of the write names the carbs of row <paramref name="id"/>.</summary>
    public static bool HoldsCarbs(Guid id) => Current.Value?.Values.Any(p => p.Carbs?.Id == id) == true;

    private sealed class Closer(IReadOnlyDictionary<string, PartsApart>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
