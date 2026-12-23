using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A row that remembers which of its fields a person changed, so its connector does not write them again
/// (<see cref="PersonEdits"/>).
/// </summary>
public interface IPersonEditedEntity : ISourcedEntity
{
    /// <summary>The field names of <see cref="PersonEdits"/> a person changed, or null when there are none.</summary>
    string[]? EditedFields { get; set; }
}
