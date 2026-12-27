namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A row of a document write-back sends that keeps no fingerprint of the send: the id upstream accepted the document
/// under, or null while nothing proves that write-back put it there. Storage only; written and read through
/// <see cref="Core.Contracts.Events.IWriteBackSentIds{T}"/>, which says what proves it.
/// </summary>
public interface IWriteBackSentId : IIdentified
{
    string? WriteBackSentId { get; set; }
}
