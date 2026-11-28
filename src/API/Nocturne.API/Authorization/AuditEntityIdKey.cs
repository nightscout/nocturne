using System.Security.Cryptography;
using System.Text;
using Nocturne.Core.Contracts.Audit;

namespace Nocturne.API.Authorization;

/// <summary>
/// HMAC-SHA256 under the instance key over a domain constant, the entity type and the id, truncated
/// to a GUID.
/// </summary>
public sealed class AuditEntityIdKey : IAuditEntityIdKey
{
    private const string Domain = "nocturne/audit-entity-id/";

    private readonly byte[] _key;

    public AuditEntityIdKey(ReadOnlySpan<byte> instanceKey)
    {
        if (instanceKey.IsEmpty)
            throw new ArgumentException("The instance key is empty.", nameof(instanceKey));
        _key = instanceKey.ToArray();
    }

    /// <inheritdoc />
    public Guid Of(string entityType, Guid id) =>
        new(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{Domain}{entityType}/{id:D}")).AsSpan(0, 16));
}
