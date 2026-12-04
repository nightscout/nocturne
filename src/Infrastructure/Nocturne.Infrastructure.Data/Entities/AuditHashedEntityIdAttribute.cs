namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks an auditable entity whose id is a credential, so its mutation audit rows record a keyed hash
/// of the id (<see cref="Core.Contracts.Audit.IAuditEntityIdKey"/>) in place of the id. Rows for one record
/// still share an <c>entity_id</c>, and a reader of the log cannot present it.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AuditHashedEntityIdAttribute : Attribute;
