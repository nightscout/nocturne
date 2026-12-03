using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>Where the insulin action time (DIA) in use comes from, in the order it is resolved.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InsulinActionTimeSource>))]
public enum InsulinActionTimeSource
{
    /// <summary>The active profile is managed by another app (e.g. Glooko, mylife), whose value always wins.</summary>
    ExternalProfile,

    /// <summary>The current primary bolus insulin.</summary>
    PrimaryInsulin,

    /// <summary>The active profile's own value.</summary>
    Profile,

    /// <summary>Nothing sets one, so insulin on board is unknown and there is no forecast.</summary>
    Unset,
}

/// <summary>The insulin action time Nocturne uses for insulin on board and predictions.</summary>
/// <param name="Source">Where <paramref name="Hours"/> comes from.</param>
/// <param name="Hours">The action time in hours; null when <see cref="InsulinActionTimeSource.Unset"/>.</param>
/// <param name="PrimaryInsulinName">
/// The current primary bolus insulin, whether or not its action time is the one in use. With no
/// primary and nothing setting an action time, a current bolus insulin that has none, since an
/// insulin with no action time is never made primary.
/// </param>
public record InsulinActionTime(InsulinActionTimeSource Source, double? Hours, string? PrimaryInsulinName);
