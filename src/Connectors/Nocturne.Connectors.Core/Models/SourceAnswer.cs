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
    ///     Whether the answer names one of <paramref name="stored"/>. If it names none, the connector can have changed to
    ///     the account of another person, whose answer says nothing of what is stored.
    /// </summary>
    public bool Knows(IEnumerable<IV4Record> stored) => stored.Any(row => row.LegacyId is { } id && Named.Contains(id));

    /// <summary>The rows of <paramref name="stored"/> that the source no longer has. One that a person edited stays.</summary>
    public IReadOnlyList<T> Removed<T>(IEnumerable<T> stored) where T : IV4Record, IPersonEditable =>
    [
        .. stored.Where(row => row.LegacyId is { } id && !Named.Contains(id)
            && row.Timestamp > After && row.Timestamp < Before
            && row.EditedFields is not { Length: > 0 }),
    ];
}
