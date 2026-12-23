using Nocturne.Core.Contracts.Events;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks the writes under way as live (<c>WriteOrigin.Live</c>), so every
/// <see cref="IWriteBackTracked"/> row they insert or modify is saved with
/// <see cref="IWriteBackTracked.WrittenLive"/> set, unless they are a <see cref="NightscoutPull"/>, which
/// write-back does not send. Ambient for the reason
/// <see cref="Services.UpstreamFingerprintScope"/> is: the origin is a repository parameter, and the rows are
/// saved by the context those repositories create.
/// </summary>
public static class LiveWriteScope
{
    private static readonly AsyncLocal<bool> Current = new();

    /// <summary>Whether write-back sends what the write under way saves.</summary>
    internal static bool MarksRows => Current.Value && !NightscoutPull.IsUnderWay;

    /// <summary>Opens the scope when <paramref name="live"/>, and closes it for the write otherwise.</summary>
    public static IDisposable Open(bool live)
    {
        var prior = Current.Value;
        Current.Value = live;
        return new Closer(prior);
    }

    private sealed class Closer(bool prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
