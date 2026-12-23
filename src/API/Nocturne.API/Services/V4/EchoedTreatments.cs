using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The write-back echoes a pull left out of the treatments it hands on, by the legacy id of the record each
/// names. The source still serves those records, so a batch written while a scope is open removes none of them
/// for being absent from it. Ambient, so that the service, the store and the decomposer between the publisher
/// and the batch do not each pass it on.
/// </summary>
internal static class EchoedTreatments
{
    private static readonly AsyncLocal<IReadOnlySet<string>?> Current = new();

    /// <summary>Names <paramref name="legacyIds"/>, beside those an enclosing scope names, until the scope is disposed.</summary>
    public static IDisposable Open(IEnumerable<string?> legacyIds)
    {
        var prior = Current.Value;
        Current.Value = legacyIds.Select(LegacyIdCase.Stored).OfType<string>().Concat(prior ?? Enumerable.Empty<string>())
            .ToHashSet(StringComparer.Ordinal);
        return new Closer(prior);
    }

    /// <summary>The legacy ids of the records the echoes left out name.</summary>
    public static IReadOnlyCollection<string> Ids => Current.Value ?? (IReadOnlyCollection<string>)[];

    /// <summary>Whether an echo left out names the record stored under <paramref name="legacyId"/>.</summary>
    public static bool Names(string legacyId) => Current.Value?.Contains(LegacyIdCase.Stored(legacyId)!) == true;

    private sealed class Closer(IReadOnlySet<string>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
