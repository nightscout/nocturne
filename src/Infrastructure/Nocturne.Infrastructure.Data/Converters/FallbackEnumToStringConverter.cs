using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Nocturne.Infrastructure.Data.Converters;

/// <summary>
/// Stores an enum as its member name, for a nullable column of an enum with no member that would be true of an unknown
/// name. A stored name this build has no member for reads as null, so a column a newer build wrote still loads after a
/// rollback or during overlap.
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
