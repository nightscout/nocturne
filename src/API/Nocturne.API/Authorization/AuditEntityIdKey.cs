using System.Security.Cryptography;
using System.Text;
using Nocturne.Core.Contracts.Audit;

namespace Nocturne.API.Authorization;

/// <summary>
/// HMAC-SHA256 over the entity type and id, truncated to a GUID, under a subkey HKDF derives from the
/// instance key for this purpose alone, so no other use of the instance key can produce the same value.
/// </summary>
/// <remarks>
/// The value depends on the instance key, so replacing the key leaves earlier rows under values no
/// face id leads to; they still group together, but a face id no longer finds them.
/// </remarks>
public sealed class AuditEntityIdKey : IAuditEntityIdKey
{
    private static readonly byte[] Purpose = "nocturne/audit-entity-id/v1"u8.ToArray();

    private readonly byte[] _key = new byte[32];

    public AuditEntityIdKey(ReadOnlySpan<byte> instanceKey)
    {
        if (instanceKey.IsEmpty)
            throw new ArgumentException("The instance key is empty.", nameof(instanceKey));
        HKDF.DeriveKey(HashAlgorithmName.SHA256, instanceKey, _key, salt: [], info: Purpose);
    }

    /// <inheritdoc />
    public Guid Of(string entityType, Guid id) =>
        new(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{entityType}/{id:D}")).AsSpan(0, 16));
}
