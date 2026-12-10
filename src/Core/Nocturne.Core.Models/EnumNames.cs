namespace Nocturne.Core.Models;

/// <summary>Reads an enum member from a stored or uploaded string.</summary>
public static class EnumNames
{
    /// <summary>
    /// Parses an enum from one defined member name, ignoring case. <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/>
    /// also accepts numeric strings, comma lists that OR members together and padding, none of which
    /// an upload's string field can be trusted to mean.
    /// </summary>
    public static bool TryParseDefined<TEnum>(string? value, out TEnum result)
        where TEnum : struct, Enum
    {
        foreach (var name in Enum.GetNames<TEnum>())
        {
            if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
            {
                result = Enum.Parse<TEnum>(name);
                return true;
            }
        }

        result = default;
        return false;
    }
}
