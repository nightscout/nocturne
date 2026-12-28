using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     Picks the one person a connector reads from the people an account can see. A site holds one person's
///     data, so a connector that cannot tell which of them that is stores nothing: it never takes the first.
/// </summary>
public static class LinkedPerson
{
    /// <summary>
    ///     The person the settings name, or the only one listed when they name nobody. Without one, the
    ///     reason is why the run stops: <see cref="ConnectorSyncReason.PatientNotFound"/> when the named
    ///     person is not listed, even if one other person is, and
    ///     <see cref="ConnectorSyncReason.PatientNotChosen"/> when more than one person fits. An empty list
    ///     with nobody named has no reason.
    /// </summary>
    /// <param name="people">The people the source lists for the account.</param>
    /// <param name="named">The connector's setting; blank when it names nobody.</param>
    /// <param name="id">The id the source reads a person's data by. Two entries with one id are one person.</param>
    /// <param name="otherNames">What else the setting may hold, tried in turn when no id matches.</param>
    public static (T? Person, ConnectorSyncReason? Problem) Choose<T>(
        IEnumerable<T> people, string? named, Func<T, string?> id, params Func<T, string?>[] otherNames)
        where T : class
    {
        var entries = people.ToList();
        var distinct = OnePerId(entries);

        if (string.IsNullOrWhiteSpace(named))
            return distinct.Count switch
            {
                0 => (null, null),
                1 => (distinct[0], null),
                _ => (null, ConnectorSyncReason.PatientNotChosen),
            };

        foreach (var name in otherNames.Prepend(id))
        {
            var matches = OnePerId(entries.Where(person => IsSame(name(person), named)));
            if (matches.Count > 0)
                return matches.Count == 1 ? (matches[0], null) : (null, ConnectorSyncReason.PatientNotChosen);
        }

        return (null, ConnectorSyncReason.PatientNotFound);

        List<T> OnePerId(IEnumerable<T> of) =>
        [
            .. of.DistinctBy(person =>
                id(person) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : (object)person),
        ];
    }

    /// <summary>Whether two names or ids are the same, apart from case and extra spaces.</summary>
    public static bool IsSame(string? one, string? other) =>
        !string.IsNullOrWhiteSpace(one) && !string.IsNullOrWhiteSpace(other)
        && string.Equals(SingleSpaced(one), SingleSpaced(other), StringComparison.OrdinalIgnoreCase);

    private static string SingleSpaced(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
