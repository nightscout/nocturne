namespace Nocturne.Core.Models.Connectors;

/// <summary>A part of the records of one source.</summary>
/// <param name="From">The time from which on records are in the part, or null for records of all dates. A span belongs to its start.</param>
/// <param name="Kinds">The record models in the part, each with the ids that are left out of it. Any other model is not in it.</param>
public sealed record SourcePart(DateTime? From, IReadOnlyDictionary<Type, KeptIds> Kinds);

/// <summary>The records of a model that a <see cref="SourcePart"/> leaves out, by the id their source stored them under.</summary>
public sealed record KeptIds
{
    public static readonly KeptIds None = new();

    /// <summary>What the ids of all the records in the part start with, when only some kinds of id are in it.</summary>
    public IReadOnlyList<string> Only { get; init; } = [];

    /// <summary>What the ids start with.</summary>
    public IReadOnlyList<string> Prefixes { get; init; } = [];

    /// <summary>Whole legacy ids.</summary>
    public IReadOnlyList<string> Ids { get; init; } = [];

    /// <summary>Whether records without a <c>SyncIdentifier</c> are left out.</summary>
    public bool WithoutSyncIdentifier { get; init; }

    /// <summary>Whether a record with these ids is left out.</summary>
    public bool Keeps(string? id, string? syncIdentifier) =>
        (Only.Count > 0 && !Only.Any(prefix => id?.StartsWith(prefix, StringComparison.Ordinal) == true))
        || (WithoutSyncIdentifier && syncIdentifier is null)
        || (id is not null && Ids.Contains(id))
        || Prefixes.Any(prefix => id?.StartsWith(prefix, StringComparison.Ordinal) == true
            || syncIdentifier?.StartsWith(prefix, StringComparison.Ordinal) == true);
}
