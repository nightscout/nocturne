namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Marks the writes under way as what an import read from a Nightscout site, so each document is matched to
/// the stored record it is a copy of, as a <see cref="NightscoutPull"/>'s is.
/// </summary>
/// <remarks>
/// Apart from a pull because an import removes nothing: a pull drops the parts of a record that an upstream
/// edit left out, and settles whose record a row is. What an import leaves in place is the next pull's to
/// settle. Ambient for the reason a pull is, and opened by the migration job alone, around each page it stores.
/// </remarks>
public static class NightscoutImport
{
    private static readonly AsyncLocal<bool> Current = new();

    /// <summary>Whether the work under way is an import.</summary>
    public static bool IsUnderWay => Current.Value;

    /// <summary>Marks the work under way as an import until disposed.</summary>
    public static IDisposable Begin()
    {
        var prior = Current.Value;
        Current.Value = true;
        return new Closer(prior);
    }

    private sealed class Closer(bool prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
