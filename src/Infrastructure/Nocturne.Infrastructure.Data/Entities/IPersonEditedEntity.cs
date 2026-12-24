using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A row that remembers which of its fields a person changed, so its connector does not write them again
/// (<see cref="PersonEdits"/>).
/// </summary>
/// <remarks>
/// Implementers make the names a concurrency token. A sync that read the row before a person's edit committed would
/// otherwise write the source's value under the person's mark, which no later sync corrects. Its save fails instead,
/// and the repository writes once more onto the row as it is then.
/// </remarks>
public interface IPersonEditedEntity : ISourcedEntity
{
    /// <summary>The field names of <see cref="PersonEdits"/> a person changed, or null when there are none.</summary>
    string[]? EditedFields { get; set; }
}
