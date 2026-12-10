using System.Globalization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.LoopAnalysis;

/// <summary>A temporary target or an override, as <see cref="AdjustmentIdentity"/> tells them apart.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AdjustmentKind>))]
public enum AdjustmentKind
{
    TemporaryTarget,
    Override,
}

/// <summary>
/// Which temporary target or override a span was, so every use of one preset is the same
/// identity: its kind and its preset or reason name, compared without case. One with no name, or
/// with a name an uploader gives every unnamed one (<see cref="DefaultNames"/>), is its kind and
/// its values: the target range in whole mg/dL and the insulin percentage.
/// </summary>
/// <remarks>
/// Equal identities have equal <see cref="Key"/>s; build one with <see cref="Create"/>, or
/// <see cref="Normalized"/> for one read from a request, so a name and its values are reduced the
/// same way wherever an identity comes from.
/// </remarks>
public sealed class AdjustmentIdentity : IEquatable<AdjustmentIdentity>
{
    public const int MaxNameLength = 200;

    /// <summary>
    /// The names uploaders give a temporary target or override the person did not name: AAPS
    /// "Custom", and "Automation" and "Wear" for one an automation or the watch set; Trio
    /// "Custom Override" and "Custom Temp Target"; and the event names a careportal entry falls back to.
    /// </summary>
    public static readonly IReadOnlySet<string> DefaultNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Custom",
        "Automation",
        "Wear",
        "Custom Override",
        "Custom Temp Target",
        "Custom Temporary Target",
        "Custom Target",
        "Override",
        "Temporary Override",
        "Temp Target",
        "Temporary Target",
    };

    public AdjustmentKind Kind { get; init; }

    /// <summary>The preset or reason name; null for an identity by values.</summary>
    public string? Name { get; init; }

    /// <summary>The low end of the target range, for an identity by values.</summary>
    public int? TargetLowMgdl { get; init; }

    /// <summary>The high end of the target range, for an identity by values.</summary>
    public int? TargetHighMgdl { get; init; }

    /// <summary>The insulin percentage of an override by values; null for a temporary target.</summary>
    public int? InsulinPercent { get; init; }

    /// <summary>A string equal for equal identities, and only for them.</summary>
    public string Key => Name is { } name
        ? $"{Kind}:name:{name.ToLowerInvariant()}"
        : string.Create(CultureInfo.InvariantCulture, $"{Kind}:values:{TargetLowMgdl}-{TargetHighMgdl}:{InsulinPercent}");

    /// <summary>
    /// The identity of an adjustment of <paramref name="kind"/> uploaded with <paramref name="name"/> and
    /// these values. A name loses a leading symbol of up to two characters with no letter or digit, as
    /// Loop prefixes a preset's emoji to a treatment's reason. A named identity drops the values.
    /// </summary>
    public static AdjustmentIdentity Create(
        AdjustmentKind kind, string? name, decimal? targetLowMgdl, decimal? targetHighMgdl, decimal? insulinPercent)
    {
        if (PresetName(name) is { } named)
            return new AdjustmentIdentity { Kind = kind, Name = named };

        var low = Whole(targetLowMgdl ?? targetHighMgdl);
        var high = Whole(targetHighMgdl ?? targetLowMgdl);
        if (low > high)
            (low, high) = (high, low);
        return new AdjustmentIdentity
        {
            Kind = kind,
            TargetLowMgdl = low,
            TargetHighMgdl = high,
            InsulinPercent = kind == AdjustmentKind.Override ? Whole(insulinPercent) : null,
        };
    }

    /// <summary>
    /// This identity as <see cref="Create"/> makes it, or null for one with a name that no longer
    /// names anything (it is now in <see cref="DefaultNames"/>) and no values. A stored named
    /// identity keeps no values, so it has nothing to fall back to, and an identity by no values
    /// would match every adjustment that has none.
    /// </summary>
    public AdjustmentIdentity? Normalized() =>
        Name is not null && PresetName(Name) is null
        && TargetLowMgdl is null && TargetHighMgdl is null && InsulinPercent is null
            ? null
            : Create(Kind, Name, TargetLowMgdl, TargetHighMgdl, InsulinPercent);

    /// <summary>
    /// <paramref name="identities"/> as stored and as read back: each <see cref="Normalized"/>, without
    /// those that name nothing and without repeats.
    /// </summary>
    public static List<AdjustmentIdentity> NormalizedSet(IEnumerable<AdjustmentIdentity?> identities) =>
        [.. identities.Select(i => i?.Normalized()).OfType<AdjustmentIdentity>().Distinct()];

    /// <summary>The name an identity is made by, or null for a missing or default one.</summary>
    public static string? PresetName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (trimmed.IndexOf(' ') is var space and > 0
            && new StringInfo(trimmed[..space]).LengthInTextElements <= 2
            && !trimmed[..space].Any(char.IsLetterOrDigit))
            trimmed = trimmed[(space + 1)..].Trim();

        return trimmed.Length == 0 || DefaultNames.Contains(trimmed) ? null : trimmed;
    }

    private static int? Whole(decimal? value) =>
        value is { } v && v is > int.MinValue and < int.MaxValue
            ? (int)Math.Round(v, MidpointRounding.AwayFromZero)
            : null;

    public bool Equals(AdjustmentIdentity? other) => other is not null && Key == other.Key;

    public override bool Equals(object? obj) => Equals(obj as AdjustmentIdentity);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key);
}
