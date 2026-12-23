namespace Nocturne.Core.Models;

/// <summary>The stored copies of one dose, which reads serve as one treatment.</summary>
/// <param name="ServedId">The <see cref="Treatment.Id"/> reads serve the dose under.</param>
/// <param name="Ids">
/// The id each live copy is served under when it has no other, by its row: a client may hold the dose under it from
/// before the copies were linked.
/// </param>
public sealed record TreatmentCopies(string ServedId, Dictionary<Guid, string> Ids);
