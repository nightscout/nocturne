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
    private static TEnum Read(string value, TEnum fallback) => StoredEnumName.Read<TEnum>(value) ?? fallback;
}

/// <summary>
/// As <see cref="FallbackEnumToStringConverter{TEnum}"/>, for a nullable column of an enum with no member that would be
/// true of an unknown name: it reads as null.
/// </summary>
internal sealed class NullFallbackEnumToStringConverter<TEnum>()
    : ValueConverter<TEnum?, string?>(
        v => v == null ? null : v.Value.ToString(),
        v => StoredEnumName.Read<TEnum>(v))
    where TEnum : struct, Enum;

internal static class StoredEnumName
{
    /// <returns>The member <paramref name="value"/> names, or null when this build has none.</returns>
    public static TEnum? Read<TEnum>(string? value)
        where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;
}
