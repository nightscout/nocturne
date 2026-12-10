namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// Deterministic choices from the story's seed: one person gets the same pick on every visit, and
/// two people with the same data get different ones. SplitMix64 over the seed and the coordinates,
/// so the result does not depend on the runtime's <see cref="Random"/>.
/// </summary>
internal static class SeededPick
{
    internal static int Below(int bound, int seed, int a, int b = 0)
    {
        if (bound <= 0)
            throw new ArgumentOutOfRangeException(nameof(bound));

        var x = ((ulong)(uint)seed << 32) ^ ((ulong)(uint)a * 0x9E3779B97F4A7C15UL) ^ (uint)b;
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        x ^= x >> 31;
        return (int)(x % (ulong)bound);
    }

    /// <summary>
    /// At most <paramref name="max"/> items of <paramref name="items"/>, evenly spaced and in their
    /// order, so a capped list still spans the year.
    /// </summary>
    internal static IReadOnlyList<T> Spread<T>(IReadOnlyList<T> items, int max)
    {
        if (items.Count <= max)
            return items;

        var picked = new T[max];
        for (var i = 0; i < max; i++)
            picked[i] = items[(int)((long)i * items.Count / max)];
        return picked;
    }
}
