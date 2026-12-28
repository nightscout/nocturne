using System.Security.Cryptography;
using System.Text;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     Shared hashing utilities for connectors.
///     Used for generating unique IDs, hashing API secrets, and account identification.
/// </summary>
public static class HashUtils
{
    /// <summary>
    ///     Computes SHA256 hash and returns as lowercase hex string.
    ///     Used for secure hashing of sensitive identifiers.
    /// </summary>
    /// <returns>Lowercase hex string of the SHA256 hash</returns>
    public static string Sha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    ///     Computes SHA1 hash and returns as lowercase hex string.
    ///     Used for Nightscout API-secret hashing, which the Nightscout <c>api-secret</c> wire
    ///     protocol mandates as SHA-1, and for the hashed keys of <see cref="ConnectorLegacyIds.Hashed"/>,
    ///     which records are already stored under. Other hashing uses SHA-256 (see <see cref="Sha256Hex"/>).
    /// </summary>
    /// <returns>Lowercase hex string of the SHA1 hash</returns>
    public static string Sha1Hex(string input)
    {
        using var sha1 = SHA1.Create();
        var hashBytes = sha1.ComputeHash(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    /// <summary>The version 5 (SHA-1, name-based) UUID of <paramref name="name"/>.</summary>
    public static Guid StableGuid(string name)
    {
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(name))[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
