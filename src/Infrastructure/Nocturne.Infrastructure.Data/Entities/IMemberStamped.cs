using Nocturne.Core.Contracts.Audit;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A record that keeps the person who wrote it, where <see cref="IWriterStamped"/> keeps the credential of an app.
/// </summary>
/// <remarks>
/// Stamped on insert by <see cref="NocturneDbContext"/> when the scope's audit actor is a person
/// (<see cref="AuditContextExtensions.IsPerson"/>), and never changed afterwards, so an edit by another member leaves
/// the row with who wrote it.
/// </remarks>
public interface IMemberStamped
{
    /// <summary>The <c>subjects</c> id of the person who inserted the row.</summary>
    Guid? CreatedBySubjectId { get; set; }
}
