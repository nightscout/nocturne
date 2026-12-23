namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>A stored record as the order the server stored records in reads it.</summary>
/// <param name="Id">The record's row id.</param>
/// <param name="ArrivedAt">When the server stored it.</param>
/// <param name="At">When its source dated it.</param>
/// <param name="LegacyId">The id its uploader gave it, if any.</param>
public sealed record StoredArrival(Guid Id, DateTime ArrivedAt, DateTime At, string? LegacyId)
{
    /// <summary>Whether it is a pump snapshot that says the pump is not suspended; one that does not say is not.</summary>
    public bool Delivering { get; init; }
}
