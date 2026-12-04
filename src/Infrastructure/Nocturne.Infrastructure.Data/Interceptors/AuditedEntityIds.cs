using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Interceptors;

/// <summary>The <c>entity_id</c> mutation audit rows record, given <see cref="AuditHashedEntityIdAttribute"/>.</summary>
internal static class AuditedEntityIds
{
    private static readonly ConcurrentDictionary<Type, bool> HashedTypes = new();

    private static readonly Lazy<string[]> HashedEntityNames = new(() => typeof(AuditedEntityIds).Assembly
        .GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAuditable).IsAssignableFrom(t) && IsHashed(t))
        .Select(MutationAuditInterceptor.EntityName)
        .ToArray());

    internal static bool IsHashed(Type entityType) =>
        HashedTypes.GetOrAdd(entityType, t => t.IsDefined(typeof(AuditHashedEntityIdAttribute), inherit: true));

    /// <summary>The id an audit row of <paramref name="entityType"/> records for <paramref name="id"/>.</summary>
    /// <exception cref="InvalidOperationException">The type's id is hashed and no key is configured.</exception>
    internal static Guid Recorded(Type entityType, Guid id, IAuditEntityIdKey? key)
    {
        if (!IsHashed(entityType))
            return id;

        var name = MutationAuditInterceptor.EntityName(entityType);
        return key?.Of(name, id) ?? throw new InvalidOperationException(
            $"{name} audit rows record a keyed hash of the id, and no {nameof(IAuditEntityIdKey)} is configured.");
    }

    /// <summary>Every <c>entity_id</c> a row about <paramref name="id"/> may record: the id, and its hash under each hashed type.</summary>
    internal static IReadOnlyList<Guid> RecordedFor(Guid id, IAuditEntityIdKey? key) =>
        key is null ? [id] : [id, .. HashedEntityNames.Value.Select(name => key.Of(name, id))];
}
