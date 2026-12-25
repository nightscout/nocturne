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
public sealed record GlookoXtReadPosition(
    DateTime ReadUpTo, DateTime LateReadAt, Guid Account, string[] Types, DateTime? OwedFrom = null, DateTime? OwedTo = null)
{
    public const string StateKey = "read-position";

    /// <summary>
    ///     This position with <paramref name="from"/> to <paramref name="to"/> owed too. The two become one stretch, so
    ///     what lies between them is read again.
    /// </summary>
    public GlookoXtReadPosition Owing(DateTime from, DateTime to) => from >= to
        ? this
        : this with { OwedFrom = TimeBounds.Earlier(from, OwedFrom), OwedTo = TimeBounds.Later(to, OwedTo) };
}
