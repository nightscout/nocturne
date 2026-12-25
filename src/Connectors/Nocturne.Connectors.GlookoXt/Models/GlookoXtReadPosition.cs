using Nocturne.Core.Models;

namespace Nocturne.Connectors.GlookoXt.Models;

/// <summary>
///     How far an account was read and stored, which the connector's vendor state holds. The newest stored record says
///     nothing about it: a person who has none of a type would have the whole history read at each sync.
/// </summary>
/// <param name="ReadUpTo">Everything from <paramref name="OwedTo"/>, or from the start of the history, to here is stored.</param>
/// <param name="LateReadAt">When the last days were last read again for records that arrived late.</param>
/// <param name="Account">Names the account that was read.</param>
/// <param name="Types">The data types that were read.</param>
/// <param name="OwedFrom">Where the history that is not read yet starts, or null when none is owed.</param>
/// <param name="OwedTo">Where it ends.</param>
/// <param name="BasalAfterOwed">The first stored basal change after <paramref name="OwedTo"/>, which ends the last one before it.</param>
/// <param name="PartialFrom">
///     Where the first stored step starts whose export or glucose could not be mapped, or null when there is none.
///     It must hold back no older step, because the cause can last.
/// </param>
/// <param name="PartialTo">Where the last of them ends.</param>
public sealed record GlookoXtReadPosition(
    DateTime ReadUpTo, DateTime LateReadAt, Guid Account, string[] Types, DateTime? OwedFrom = null, DateTime? OwedTo = null,
    DateTime? BasalAfterOwed = null, DateTime? PartialFrom = null, DateTime? PartialTo = null)
{
    public const string StateKey = "read-position";

    /// <summary>
    ///     This position with <paramref name="from"/> to <paramref name="to"/> owed too. The two become one stretch, so
    ///     what lies between them is read again.
    /// </summary>
    public GlookoXtReadPosition Owing(DateTime from, DateTime to) => from >= to
        ? this
        : this with { OwedFrom = TimeBounds.Earlier(from, OwedFrom), OwedTo = TimeBounds.Later(to, OwedTo) };

    public GlookoXtReadPosition NotWhole(DateTime from, DateTime to) => this with
    {
        PartialFrom = TimeBounds.Earlier(from, PartialFrom),
        PartialTo = TimeBounds.Later(to, PartialTo),
    };

    /// <summary>This position with the steps that were not whole owed again.</summary>
    public GlookoXtReadPosition OwingWhatWasNotWhole() => this is { PartialFrom: { } from, PartialTo: { } to }
        ? Owing(from, to) with
        {
            BasalAfterOwed = OwedTo >= to ? BasalAfterOwed : null,
            PartialFrom = null,
            PartialTo = null,
        }
        : this;
}
