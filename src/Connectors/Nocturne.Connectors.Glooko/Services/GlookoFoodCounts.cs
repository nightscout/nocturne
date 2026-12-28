namespace Nocturne.Connectors.Glooko.Services;

/// <summary>The foods and meals a run read, over all its date chunks, and what became of those Glooko sent without an id.</summary>
internal sealed class GlookoFoodCounts
{
    internal int Foods { get; set; }

    internal int FoodsWithoutId { get; set; }

    internal int Meals { get; set; }

    internal int MealsWithoutId { get; set; }

    /// <summary>The foods taken as a stored food with the same name, time and carbs.</summary>
    internal int SameName { get; set; }
}
