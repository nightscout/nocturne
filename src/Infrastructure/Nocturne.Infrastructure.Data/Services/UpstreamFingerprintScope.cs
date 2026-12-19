namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// The upstream fingerprints the writes under way belong to. While a scope is open, every save of an
/// <see cref="Entities.IUpstreamFingerprinted"/> row it names writes the fingerprint it gives in the same
/// statement, null included. A row the scope does not name keeps its fingerprint.
/// </summary>
/// <remarks>
/// Ambient rather than passed, because the rows are written by the repositories a decomposer calls,
/// each on a context of its own. Two rules open one. A connector publish (<see cref="Open"/>) names the
/// fingerprint of each record it hands over by data source and legacy id, since only its own rows carry its
/// fingerprints. A record decomposed with no scope open, which is another uploader restating it through the v1
/// API, names null by legacy id alone (<see cref="OpenRestated"/>): the row keeps the source it was stored
/// with, and its connector then takes the record as it stands as its new baseline rather than overwriting it.
/// Every other write (a v4 edit, a sweep) opens none, so an edit made in Nocturne keeps the fingerprint and
/// survives until the source changes the record. Work started inside a scope through <c>Task.Run</c> or left
/// running after it closes captures the scope too, so nothing that writes these rows may be launched that way.
/// </remarks>
public static class UpstreamFingerprintScope
{
    private static readonly AsyncLocal<State?> Current = new();

    public static bool IsOpen => Current.Value is not null;

    /// <summary>Whether the writes under way are a connector's publish (<see cref="Open"/>).</summary>
    public static bool IsConnectorPublish => Current.Value?.Published is not null;

    public static IDisposable Open(IReadOnlyDictionary<(string? Source, string LegacyId), string?> fingerprints)
        => Enter(new State(fingerprints, null));

    /// <summary>
    /// <see cref="Open"/> naming no fingerprint, for a connector publish of records that carry none, so its
    /// writes are still known as the connector's (<see cref="IsConnectorPublish"/>).
    /// </summary>
    public static IDisposable OpenUnfingerprinted() =>
        Open(new Dictionary<(string? Source, string LegacyId), string?>());

    /// <summary>Clears the fingerprint of every row stored under one of <paramref name="legacyIds"/>, whatever its source.</summary>
    public static IDisposable OpenRestated(IReadOnlySet<string> legacyIds) => Enter(new State(null, legacyIds));

    internal static bool TryGet(string? source, string legacyId, out string? fingerprint)
    {
        fingerprint = null;
        return Current.Value is { } scope
            && (scope.Restated?.Contains(legacyId) == true
                || scope.Published?.TryGetValue((source, legacyId), out fingerprint) == true);
    }

    private static Closer Enter(State scope)
    {
        var prior = Current.Value;
        Current.Value = scope;
        return new Closer(prior);
    }

    private sealed record State(
        IReadOnlyDictionary<(string? Source, string LegacyId), string?>? Published, IReadOnlySet<string>? Restated);

    private sealed class Closer(State? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
