using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>Stores records whose sender chose the id, so that it can send a create again.</summary>
/// <typeparam name="T">The V4 record type stored by this repository.</typeparam>
public interface IRepeatableCreateRepository<T> where T : class, IV4Record
{
    /// <summary>
    /// Stores <paramref name="model"/> under its <see cref="IV4Record.Id"/>. When the id is already stored, a
    /// <paramref name="repeat"/> writes the model onto that record, and any other create leaves it as it is.
    /// </summary>
    /// <returns>The stored record.</returns>
    /// <exception cref="RecreationBlockedException">
    /// The id is held by a deleted record, by one that follows an upstream source, or by one the writer cannot reach.
    /// </exception>
    Task<T> CreateOnceAsync(T model, bool repeat, WriteOrigin origin, CancellationToken ct = default);
}
