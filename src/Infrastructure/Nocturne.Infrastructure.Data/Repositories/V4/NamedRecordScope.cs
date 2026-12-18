namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The legacy ids of the stored records the writes under way name: an edit of that record, or a re-send
/// under the id reads serve it by. Such a write replaces the record whatever client ids it carries, as
/// Nightscout replaces the document a PUT or an upsert by <c>_id</c> names
/// (<see cref="DecomposedTreatmentTables.IsStoredRecord"/>). Ambient for the reason
/// <see cref="Services.UpstreamFingerprintScope"/> is.
/// </summary>
public static class NamedRecordScope
{
    private static readonly AsyncLocal<IReadOnlySet<string>?> Current = new();

    /// <summary>Names <paramref name="legacyIds"/>, beside those an enclosing scope names, until the scope is disposed.</summary>
    public static IDisposable Open(IReadOnlySet<string> legacyIds)
    {
        var prior = Current.Value;
        Current.Value = prior is null ? legacyIds : new HashSet<string>([.. prior, .. legacyIds], StringComparer.Ordinal);
        return new Closer(prior);
    }

    /// <summary>Whether a write under way names the stored record <paramref name="legacyId"/>.</summary>
    public static bool Names(string legacyId) => Current.Value?.Contains(legacyId) == true;

    private sealed class Closer(IReadOnlySet<string>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
