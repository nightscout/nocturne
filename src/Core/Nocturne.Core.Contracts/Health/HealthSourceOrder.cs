using Nocturne.Core.Constants;

namespace Nocturne.Core.Contracts.Health;

/// <summary>
/// Which of the sources that sent steps or heart rate for a local day owns that day: the chosen source if it sent any,
/// else the first of a fixed order. Reports and lists show the records of the owner only, so a day never mixes two
/// sources, and a day the owner covers in part stays low. The other records stay stored.
/// </summary>
/// <remarks>
/// The fixed order puts a source that measured the day before one that copies what another service holds
/// (<see cref="DataSources.IsRelay"/>), records with no source name after both, and demo data last. Sources of one place
/// follow by name, so the owner never depends on which of them uploaded first. A source copied from another Nocturne
/// instance (<see cref="HealthSourceName"/>) has the place of the source it is there, after that source itself. A stored source is told apart by its exact
/// name; the choice and the order ignore case. Records with no source name cannot be chosen.
/// </remarks>
/// <param name="chosen">The source a person chose, or null for the fixed order alone.</param>
public sealed class HealthSourceOrder(string? chosen) : IComparer<string?>
{
    /// <summary>The source a person chose, or null when Nocturne picks one.</summary>
    public string? Chosen { get; } = string.IsNullOrEmpty(chosen) ? null : chosen;

    private static readonly string[] First =
        [DataSources.GoogleHealthConnector, DataSources.OuraConnector, DataSources.XDrip];

    public int Compare(string? x, string? y)
    {
        var (first, second) = (HealthSourceName.Parse(x), HealthSourceName.Parse(y));
        var byRank = Rank(x, first).CompareTo(Rank(y, second));
        if (byRank == 0)
            byRank = CopyRank(first).CompareTo(CopyRank(second));
        return byRank != 0 ? byRank : string.CompareOrdinal(x, y);
    }

    /// <summary>
    /// How many instances a record was copied through. A copy with no known origin can be of several sources, so any named
    /// one comes before it.
    /// </summary>
    private static int CopyRank(HealthSourceName source) => !source.IsCopied ? 0 : source.Origin is null ? 100 : 1 + CopyRank(HealthSourceName.Parse(source.Origin));

    private int Rank(string? name, HealthSourceName parts)
    {
        if (IsChosen(name))
            return -1;

        while (parts.Origin is not null)
            parts = HealthSourceName.Parse(parts.Origin);
        var source = parts.DataSource;
        if (string.IsNullOrEmpty(source))
            return First.Length + 2;
        if (DataSources.IsEphemeral(source))
            return First.Length + 3;

        var named = Array.FindIndex(First, s => string.Equals(s, source, StringComparison.OrdinalIgnoreCase));
        if (named >= 0)
            return named;
        return DataSources.IsRelay(source) ? First.Length + 1 : First.Length;
    }

    public bool IsChosen(string? source) =>
        Chosen is not null && string.Equals(source, Chosen, StringComparison.OrdinalIgnoreCase);
}
