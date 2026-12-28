using Nocturne.Core.Models;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A row a legacy treatment is stored as, which keeps the hash its legacy id goes upstream under. The copy a pull
/// brings back names the row by that hash alone, and a hash does not turn back into the key, so it is stored and
/// indexed: the row is then found whatever time either has.
/// </summary>
/// <remarks>
/// <see cref="NocturneDbContext.StampForSave"/> keeps it in step with the legacy id. A bulk update that writes the
/// legacy id writes this beside it. A row stored before the column, or by an older version during an update, has none
/// until <see cref="Services.WireHashBackfill"/> reaches it.
/// </remarks>
public interface IWireHashedKey : ILegacyIdentified
{
    /// <summary><see cref="MongoObjectId.HashOf"/> of the legacy id; null for an id that goes upstream in a form that turns back into it.</summary>
    string? LegacyIdHash { get; set; }
}
