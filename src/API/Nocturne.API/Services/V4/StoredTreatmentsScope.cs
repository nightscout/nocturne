using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The treatments a write under way found stored, by legacy id. A record it adds to one of them, such as the Note of
/// notes an edit adds to a bolus, is new, and the treatment is not. Ambient, as the repositories that report a new
/// record know nothing of its treatment.
/// </summary>
internal static class StoredTreatmentsScope
{
    private static readonly AsyncLocal<IReadOnlySet<string>?> Current = new();

    public static IDisposable Open(IEnumerable<string> legacyIds)
    {
        var prior = Current.Value;
        Current.Value = legacyIds.Select(id => LegacyIdCase.Stored(id)!).Concat(prior ?? new HashSet<string>()).ToHashSet(StringComparer.Ordinal);
        return new Closer(prior);
    }

    public static bool Holds(string? legacyId) =>
        legacyId is not null && Current.Value?.Contains(LegacyIdCase.Stored(legacyId)!) == true;

    private sealed class Closer(IReadOnlySet<string>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
