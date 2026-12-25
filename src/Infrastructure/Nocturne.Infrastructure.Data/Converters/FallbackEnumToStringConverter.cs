using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Nocturne.Infrastructure.Data.Converters;

/// <summary>
/// Stores an enum as its member name. A stored name this build has no member for reads as
/// <paramref name="fallback"/>, so a column a newer build wrote still loads after a rollback
/// or during overlap.
/// </summary>
/// <param name="fallback">What an unknown stored name reads as.</param>
internal sealed class FallbackEnumToStringConverter<TEnum>(TEnum fallback)
    : ValueConverter<TEnum, string>(
        v => v.ToString()!,
        v => Read(v, fallback))
    where TEnum : struct, Enum
{
    private static TEnum Read(string value, TEnum fallback)
    {
        if (Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            return parsed;

        return fallback;
    }
}
