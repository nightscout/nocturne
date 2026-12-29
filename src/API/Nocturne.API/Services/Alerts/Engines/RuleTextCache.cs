using System.Collections.Concurrent;

namespace Nocturne.API.Services.Alerts.Engines;

/// <summary>
/// What was read from the text of a rule's conditions, kept by that text. The cache is cleared whole
/// before it goes past <see cref="MaxEntries"/> or <see cref="MaxTotalLength"/>, and does not keep a rule
/// longer than <see cref="MaxLength"/>, which is then read again at each use.
/// </summary>
/// <param name="lengthOf">The characters of text in a key.</param>
internal sealed class RuleTextCache<TKey, TValue>(Func<TKey, int> lengthOf) where TKey : notnull
{
    internal const int MaxEntries = 4096;

    /// <summary>The conditions of a rule are a few hundred characters, so this holds every entry of an ordinary site.</summary>
    internal const int MaxTotalLength = 4_000_000;

    internal const int MaxLength = 2 * AlertRuleLimits.MaxTreeLength;

    private readonly ConcurrentDictionary<TKey, TValue> _kept = new();
    private readonly Lock _writes = new();
    private long _length;

    internal int Count => _kept.Count;

    public bool TryGetValue(TKey key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TValue value) =>
        _kept.TryGetValue(key, out value);

    public void Keep(TKey key, TValue value)
    {
        var length = lengthOf(key);
        if (length > MaxLength)
            return;

        lock (_writes)
        {
            if (_kept.Count >= MaxEntries || _length + length > MaxTotalLength)
                Clear();
            if (_kept.TryAdd(key, value))
                _length += length;
        }
    }

    public void Clear()
    {
        lock (_writes)
        {
            _kept.Clear();
            _length = 0;
        }
    }
}
