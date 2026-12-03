using System.Globalization;

namespace Nocturne.API.Services.Wrapped;

/// <summary>
/// The per-person, per-year seed that picks the dots, the examples and the order of equally ranked slides,
/// stable across processes (32-bit FNV-1a over UTF-16 code units, as the design prototype hashes).
/// </summary>
public static class WrappedSeed
{
    private const uint Offset = 2166136261;
    private const uint Prime = 16777619;

    public static int Of(Guid tenantId, Guid subjectId, int year) =>
        unchecked((int)Hash(string.Create(CultureInfo.InvariantCulture, $"{tenantId:N}:{subjectId:N}:{year}")));

    /// <summary>The tie-break of the slide <paramref name="key"/> names under <paramref name="seed"/>.</summary>
    public static uint Rank(int seed, string key) => Hash(string.Create(CultureInfo.InvariantCulture, $"{seed}:{key}"));

    public static uint Hash(string text)
    {
        var hash = Offset;
        foreach (var c in text)
            hash = unchecked((hash ^ c) * Prime);
        return hash;
    }
}
