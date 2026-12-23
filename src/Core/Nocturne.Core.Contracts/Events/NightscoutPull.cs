namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Marks the writes and announcements under way as what the Nightscout connector pulled, so write-back
/// sends none of them back to where they came from.
/// </summary>
/// <remarks>
/// The mark comes from the write, never from a record: a <c>data_source</c> names who stored a row, which an
/// edit made in Nocturne keeps, and any uploader can claim one in a body. Ambient because the writes run
/// through every record service and repository down to the sinks, and the mark must not depend on each of
/// them passing it on. Opened around every store the connector reaches, by the one proxy it holds them
/// through, and around the announcement of a connector row that nothing changed.
/// </remarks>
public static class NightscoutPull
{
    private static readonly AsyncLocal<bool> Current = new();

    /// <summary>Whether the work under way is a pull.</summary>
    public static bool IsUnderWay => Current.Value;

    /// <summary>Marks the work under way as a pull until disposed.</summary>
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
