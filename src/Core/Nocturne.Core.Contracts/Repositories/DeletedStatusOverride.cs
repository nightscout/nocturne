using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>A soft-deleted override span stored under the key of a deleted device status.</summary>
/// <param name="Tombstone">The span's row.</param>
/// <param name="Span">The span as it was deleted.</param>
/// <param name="SentOverrideJson">The override the status sent, null when it is not stored.</param>
public sealed record DeletedStatusOverride(StoredTombstone Tombstone, StateSpan Span, string? SentOverrideJson);
