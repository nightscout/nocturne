namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
/// The ids of the stored rows of records that Glooko sent as deleted. An id that a live record of the same answer has
/// too is left out, because the row is then the live one's.
/// </summary>
public sealed record GlookoDeletedRows
{
    public IReadOnlySet<string> Boluses { get; init; } = new HashSet<string>();

    public IReadOnlySet<string> Carbs { get; init; } = new HashSet<string>();

    public IReadOnlySet<string> BasalInjections { get; init; } = new HashSet<string>();

    /// <summary>The external ids of the food entries.</summary>
    public IReadOnlySet<string> FoodEntries { get; init; } = new HashSet<string>();
}
