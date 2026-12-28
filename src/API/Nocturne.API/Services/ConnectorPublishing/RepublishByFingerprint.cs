using Nocturne.Core.Models;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>What a record a source already holds needs, by the fingerprints its stored rows carry.</summary>
internal enum FingerprintVerdict
{
    /// <summary>No row carries a fingerprint: the record is taken as it stands and stamped, not written.</summary>
    Stamp,

    /// <summary>A row carries a fingerprint other than the current one: the source changed the record.</summary>
    Write,

    /// <summary>Every row carries the current fingerprint.</summary>
    Keep,
}

/// <summary>
/// The rule a connector republishes a record it holds under: write it again only when its fingerprint
/// differs from the one its rows carry, and stamp the rows that carry none with the current one instead.
/// One instance judges one batch and collects the baselines it stamps.
/// </summary>
internal sealed class RepublishByFingerprint
{
    private readonly Dictionary<string, string> _baselines = new(StringComparer.Ordinal);

    public static FingerprintVerdict Verdict(IReadOnlyCollection<string?> prior, string fingerprint)
    {
        if (prior.All(f => f is null))
            return FingerprintVerdict.Stamp;

        return prior.All(f => KeptFieldsFingerprint.Names(f, fingerprint)) ? FingerprintVerdict.Keep : FingerprintVerdict.Write;
    }

    /// <summary>Judges one record, and queues its baseline when the verdict is <see cref="FingerprintVerdict.Stamp"/>.</summary>
    /// <returns>Whether the record is to be written again.</returns>
    public bool ShouldWrite(string id, IReadOnlyCollection<string?> prior, string fingerprint)
    {
        var verdict = Verdict(prior, fingerprint);
        if (verdict == FingerprintVerdict.Stamp)
            _baselines[id] = fingerprint;

        return verdict == FingerprintVerdict.Write;
    }

    public Task StampAsync(Func<IReadOnlyDictionary<string, string>, Task> stamp)
        => _baselines.Count == 0 ? Task.CompletedTask : stamp(_baselines);
}
