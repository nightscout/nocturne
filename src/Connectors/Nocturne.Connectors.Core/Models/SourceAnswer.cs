using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     One read of a source that holds every record it has between two times. A stored record from between them that the
///     answer does not name was removed at the source, or replaced under another id.
/// </summary>
/// <param name="After">The time after which the answer is whole.</param>
/// <param name="Before">The time before which the answer is whole.</param>
/// <param name="Named">
///     The legacy ids of every record of the answer, one that could not be mapped too. An answer with a record that has no
///     id proves nothing, since any stored record can be that one.
/// </param>
public sealed record SourceAnswer(DateTime After, DateTime Before, IReadOnlySet<string> Named)
{
    /// <summary>
    ///     The rows of <paramref name="stored"/> that the source no longer has. One that a person edited stays, and so does one
    ///     stored before <paramref name="accountSince"/>: it can be from another account, of which the answer says nothing.
    /// </summary>
    public IReadOnlyList<T> Removed<T>(IEnumerable<T> stored, DateTime accountSince) where T : IV4Record, IPersonEditable =>
    [
        .. stored.Where(row => row.LegacyId is { } id && !Named.Contains(id)
            && row.Timestamp > After && row.Timestamp < Before
            && row.CreatedAt >= accountSince
            && row.EditedFields is not { Length: > 0 }),
    ];
}

/// <summary>The account a connector reads now, and since when, as its vendor state keeps it.</summary>
/// <param name="Account">A hash of the id the source gives the person, or of the name the connector signs in with.</param>
/// <param name="Since">When this account was first read after any other one.</param>
public sealed record AccountRead(string Account, DateTime Since)
{
    public const string VendorStateKey = "accountRead";
}
