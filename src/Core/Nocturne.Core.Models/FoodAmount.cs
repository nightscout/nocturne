using System.Text.Json.Serialization.Metadata;

namespace Nocturne.Core.Models;

/// <summary>
/// An amount a food document states or leaves out. Its property reads 0 for both, so the field behind it is null
/// until the amount is set: a 0 a client sent is served to v1 and v3, and one nobody sent is not.
/// </summary>
/// <param name="Name">The wire name.</param>
/// <param name="Get">The amount, or null when it is not stated.</param>
/// <param name="Set">Sets the amount; null makes it not stated.</param>
public sealed record FoodAmount<T>(string Name, Func<T, double?> Get, Action<T, double?> Set);

/// <summary>JSON contract modifiers for the <see cref="FoodAmount{T}"/> of a <see cref="Food"/> and a <see cref="QuickPickFood"/>.</summary>
public static class FoodAmounts
{
    /// <summary>Leaves an amount out of a document that does not state it.</summary>
    public static void OmitUnstated(JsonTypeInfo typeInfo) => Serve(typeInfo, unstated: false);

    /// <summary>Writes every amount, as 0 where the document does not state it.</summary>
    public static void WriteAll(JsonTypeInfo typeInfo) => Serve(typeInfo, unstated: true);

    private static void Serve(JsonTypeInfo typeInfo, bool unstated)
    {
        if (typeInfo.Type == typeof(Food))
            Serve(typeInfo, Food.Amounts, unstated);
        else if (typeInfo.Type == typeof(QuickPickFood))
            Serve(typeInfo, QuickPickFood.Amounts, unstated);
    }

    private static void Serve<T>(JsonTypeInfo typeInfo, IReadOnlyList<FoodAmount<T>> amounts, bool unstated)
    {
        foreach (var amount in amounts)
            typeInfo.Properties.Single(p => p.Name == amount.Name).ShouldSerialize =
                (food, _) => unstated || amount.Get((T)food) is not null;
    }
}
