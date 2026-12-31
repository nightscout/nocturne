namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A row of a type whose records leave their duplicate group when a source corrects them
/// (<see cref="Core.Contracts.Infrastructure.IDuplicateLinker.RelinkAsync"/>). A deleted copy whose upstream document
/// stayed for the row is found through the group alone, so the row keeps the ids of those it leaves behind. Storage
/// only; written and read through <see cref="Repositories.V4.StayedCopies"/>.
/// </summary>
public interface IKeepsStayedCopies : IWriteBackSent, ISoftDeletable
{
    Guid[]? StayedCopyIds { get; set; }
}
