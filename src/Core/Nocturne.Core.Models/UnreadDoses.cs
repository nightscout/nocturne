namespace Nocturne.Core.Models;

/// <summary>
/// The doses a Nightscout document holds in a form Nocturne does not read (<see cref="Treatment.UnreadDoses"/>).
/// How much each is, is unknown: it is neither zero nor removed, so what is stored of it stays as it is.
/// </summary>
[Flags]
public enum UnreadDoses
{
    None = 0,

    /// <summary>
    /// An <c>insulin</c> that is not a number, or a non-zero <c>amount</c> with no <c>insulin</c>. Not set for a temp
    /// basal that has a rate or a percent.
    /// </summary>
    Insulin = 1,

    /// <summary>A <c>carbs</c> that is not a number.</summary>
    Carbs = 2,

    /// <summary>
    /// The rate of a temp basal: an <c>absolute</c> that is not a number or, with no <c>absolute</c>, a <c>percent</c>
    /// that is not one with no <c>rate</c> that is, or a <c>rate</c> that is not one with no <c>percent</c> that is. Not
    /// set for a cancel, whose <c>duration</c> is zero. Also set for a <c>duration</c> that is not a number with no
    /// <c>durationInMilliseconds</c>: how long the rate ran is part of the dose.
    /// </summary>
    Rate = 4,
}
