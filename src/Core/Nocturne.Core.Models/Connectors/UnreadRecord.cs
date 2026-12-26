using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Nocturne.Core.Models.Connectors;

/// <summary>What a connector could not read, stored by name.</summary>
public enum UnreadRecordKind
{
    /// <summary>A whole record, whatever it holds.</summary>
    Record,

    /// <summary>The carbs of a treatment.</summary>
    Carbs,

    /// <summary>The insulin of a dose or a temporary basal rate, without which insulin on board is wrong.</summary>
    Insulin,

    /// <summary>A rate of a basal program.</summary>
    BasalProgram,
}

/// <summary>A record a source holds in a form the connector could not read, so the sync left it out.</summary>
/// <param name="Kind">What could not be read.</param>
/// <param name="Key">
/// Which record of the connector it is (<see cref="KeyOf"/>). It never holds a value of the record as it was sent
/// (<see cref="DigestOf"/>).
/// </param>
/// <param name="At">The time of the record in UTC, or null when that is not known either.</param>
public sealed record UnreadRecord(UnreadRecordKind Kind, string Key, DateTime? At)
{
    public const int KeyMaxLength = 128;

    /// <summary>The name of a basal program; null for any other kind.</summary>
    public string? Name { get; init; }

    /// <summary>Whether an earlier version of the basal program stays in use.</summary>
    public bool KeepsEarlierVersion { get; init; }

    /// <summary>Whether the basal program is the one the pump runs.</summary>
    public bool IsActive { get; init; }

    /// <summary>
    /// The key made of <paramref name="parts"/>, which the source or the connector gives. One that is long or not
    /// printable ASCII is hashed, so every key fits its column.
    /// </summary>
    public static string KeyOf(params ReadOnlySpan<object?> parts)
    {
        var texts = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            texts[i] = Convert.ToString(parts[i], CultureInfo.InvariantCulture) ?? "";

        var key = string.Join(':', texts);
        return key.Length <= KeyMaxLength && key.All(c => c is >= ' ' and <= '~')
            ? key
            : DigestOf(key);
    }

    /// <summary>Stands in a key for the content of a record, when nothing else tells the record apart.</summary>
    public static string DigestOf(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.Unicode.GetBytes(content)));
}

/// <summary>An <see cref="UnreadRecord"/> a connector still has to read.</summary>
/// <param name="Id">The id of the row.</param>
/// <param name="ConnectorName">The canonical name of the connector.</param>
/// <param name="Record">What could not be read.</param>
/// <param name="FirstLeftOutAt">When a sync first left it out.</param>
/// <param name="AnnouncedAt">When the owners were told of it, or null when they were not.</param>
/// <param name="DismissedAt">When a person dismissed it, or null while the connector shows it.</param>
public sealed record StandingUnreadRecord(
    Guid Id,
    string ConnectorName,
    UnreadRecord Record,
    DateTime FirstLeftOutAt,
    DateTime? AnnouncedAt,
    DateTime? DismissedAt);
