using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Core.Models;

/// <summary>
/// An amount a food document states or leaves out. Its property reads 0 for both, so the field behind it is null
/// until the amount is set: a 0 a client sent is served to v1 and v3, and one nobody sent is not. A reader that takes
/// a null, a blank or an unreadable amount sets <see cref="double.NaN"/>, which the property never holds.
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

    /// <summary>Reads an amount that is null, blank or no finite number as one the document does not state.</summary>
    public static void ReadUnreadableAsUnstated(JsonTypeInfo typeInfo)
    {
        foreach (var property in typeInfo.Properties.Where(p => IsAmount(typeInfo.Type, p.Name)))
            property.CustomConverter = new Converter();
    }

    /// <summary>Whether the field <paramref name="name"/> of <paramref name="document"/> is an amount.</summary>
    public static bool IsAmount(Type document, string name) =>
        document == typeof(Food) ? Food.Amounts.Any(amount => amount.Name == name)
        : document == typeof(QuickPickFood) && QuickPickFood.Amounts.Any(amount => amount.Name == name);

    internal static double? Stated(double value) => double.IsNaN(value) ? null : value;

    private sealed class Converter : FlexibleDoubleConverter
    {
        private static readonly FlexibleNullableDoubleConverter Amount = new();

        public override bool HandleNull => true;

        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Amount.Read(ref reader, typeof(double?), options) ?? double.NaN;
    }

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
