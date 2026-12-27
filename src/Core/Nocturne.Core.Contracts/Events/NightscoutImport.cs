namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Marks the writes under way as what an import read from a Nightscout site, so each document is matched to
/// the stored record it is a copy of, as a <see cref="NightscoutPull"/>'s is.
/// </summary>
/// <remarks>
/// Apart from a pull because an import removes nothing: a pull drops the parts of a record that an upstream
/// edit left out, and settles whose record a row is. What an import leaves in place is the next pull's to
/// settle. Ambient for the reason a pull is, and opened by the migration job alone, around each part of a page it stores.
/// </remarks>
public static class NightscoutImport
{
    private static readonly AsyncLocal<ImportedRows?> Current = new();

    /// <summary>Whether the work under way is an import.</summary>
    public static bool IsUnderWay => Current.Value is not null;

    /// <summary>What the import under way has noted of its rows, or null outside one.</summary>
    public static ImportedRows? Rows => Current.Value;

    /// <summary>Marks the work under way as an import until disposed.</summary>
    /// <param name="rows">What the import's earlier pages noted, which this one adds to. Null for a page that is the whole import.</param>
    public static IDisposable Begin(ImportedRows? rows = null)
    {
        var prior = Current.Value;
        Current.Value = rows ?? new ImportedRows();
        return new Closer(prior);
    }

    private sealed class Closer(ImportedRows? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
