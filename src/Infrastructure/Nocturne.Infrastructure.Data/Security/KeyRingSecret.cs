using System.Text;
using Microsoft.Extensions.Configuration;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Shared.Services;

namespace Nocturne.Infrastructure.Data.Security;

/// <summary>
/// The secret that encrypts the Data Protection key ring (<see cref="ServiceNames.ConfigKeys.DataProtectionKey"/>).
/// It is kept outside the database, so the database or a backup of it cannot by itself unprotect
/// what the key ring protects, the TOTP secrets, the sign-in provider client secrets and the peer signing key among them.
/// </summary>
/// <remarks>
/// Not derived from the instance key: an operator can change that, and the peer signing key, which
/// other servers pin, must outlive the change.
/// </remarks>
public sealed class KeyRingSecret
{
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("Nocturne.DataProtection.KeyRing");

    private readonly byte[]? _key;

    public KeyRingSecret(IConfiguration configuration)
    {
        var secret = configuration[ServiceNames.ConfigKeys.DataProtectionKey];
        _key = string.IsNullOrWhiteSpace(secret) ? null : AesGcmSecretBox.DeriveKey(secret, Salt);
    }

    public bool IsConfigured => _key is not null;

    internal static string NotSetMessage =>
        $"The Data Protection key ring cannot be read: it is encrypted and {ServiceNames.ConfigKeys.DataProtectionKey} "
        + "is not set. Give it the value this installation was set up with, then start Nocturne again.";

    internal static string WrongSecretMessage =>
        $"The Data Protection key ring cannot be read with the {ServiceNames.ConfigKeys.DataProtectionKey} that is set. "
        + "Give it the value the key ring was encrypted with, then start Nocturne again. Nocturne does not make a "
        + "new key ring, because the stored TOTP secrets, sign-in provider (OIDC) client secrets and peer signing key are readable only with the old one.";

    internal static string DamagedMessage =>
        "A stored Data Protection key cannot be read because its text is damaged. "
        + $"The cause is not {ServiceNames.ConfigKeys.DataProtectionKey}. Restore the database from a backup, "
        + "or see the installation guide for the last-resort reset.";

    internal byte[] Seal(byte[] plaintext) => AesGcmSecretBox.Seal(Key, plaintext);

    internal byte[] Open(byte[] sealedValue) => AesGcmSecretBox.Open(Key, sealedValue);

    private byte[] Key => _key ?? throw new InvalidOperationException(NotSetMessage);
}
