namespace Nocturne.Core.Contracts.Audit;

/// <summary>
/// Keys the <c>entity_id</c> a mutation audit row records for a record whose id is a credential, so
/// rows for one record still share an id and a reader of the log cannot present it.
/// </summary>
public interface IAuditEntityIdKey
{
    /// <summary>
    /// The <c>entity_id</c> recorded for <paramref name="id"/> of <paramref name="entityType"/>: the same for
    /// the same pair on this instance, and not computable without the instance's secret.
    /// </summary>
    Guid Of(string entityType, Guid id);
}
