namespace Nocturne.Core.Models;

/// <summary>The stored copies of one dose, which reads serve as one treatment.</summary>
/// <param name="ServedId">The <see cref="Treatment.Id"/> reads serve the dose under.</param>
/// <param name="Ids">
/// The id each live copy has of its own, by its row: its uploader holds the dose under it from the answer to its create.
/// </param>
public sealed record TreatmentCopies(string ServedId, Dictionary<Guid, string> Ids);
