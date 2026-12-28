using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Models;

/// <summary>The people a connector's account follows, or why they could not be listed.</summary>
public class ConnectorPeopleResult
{
    /// <summary>Whether the connector can list people.</summary>
    public bool Supported { get; init; }

    /// <summary>The people, in the order the source gives them. Null unless the source answered.</summary>
    public IReadOnlyList<ConnectorPerson>? People { get; init; }

    /// <summary>
    ///     Whether the sign-in details have to be entered first: a required one is missing, or they were
    ///     changed and the stored secret belongs to the old ones.
    /// </summary>
    public bool SignInNeeded { get; init; }

    /// <summary>Why the source gave no list; null when it did or was not asked.</summary>
    public ConnectorSyncReason? Reason { get; init; }

    public static ConnectorPeopleResult NotSupported() => new();

    public static ConnectorPeopleResult Of(IReadOnlyList<ConnectorPerson> people) => new() { Supported = true, People = people };

    public static ConnectorPeopleResult NeedsSignIn() => new() { Supported = true, SignInNeeded = true };

    public static ConnectorPeopleResult Failed(ConnectorSyncReason reason) => new() { Supported = true, Reason = reason };
}

/// <summary>One person a follower account sees.</summary>
public class ConnectorPerson
{
    /// <summary>The value the connector's configuration names this person by.</summary>
    public required string Id { get; init; }

    /// <summary>The person's name, or null when the source gives none.</summary>
    public string? Name { get; init; }

    /// <summary>
    ///     What else the configuration may name this person by, as the sync reads it. Another person can have the same.
    /// </summary>
    public IReadOnlyList<string> OtherNames { get; init; } = [];

    /// <summary>
    ///     The name of a person called <paramref name="firstName"/> and <paramref name="lastName"/>, either of which a
    ///     source can leave out.
    /// </summary>
    public static string? FullName(string? firstName, string? lastName)
    {
        var name = $"{firstName?.Trim()} {lastName?.Trim()}".Trim();
        return name.Length > 0 ? name : null;
    }
}
