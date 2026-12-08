using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Security;

/// <summary>
/// The startup pass that brings the stored Data Protection key ring under <see cref="KeyRingSecret"/>.
/// It encrypts, in place, each key stored before the secret was set, and refuses to start when an
/// encrypted key cannot be read.
/// </summary>
/// <remarks>
/// It has to run before anything protects or unprotects a payload. Data Protection, given a key it
/// cannot decrypt, does not stop: it makes a new key and carries on, which leaves every stored
/// payload unreadable while the server looks healthy.
/// </remarks>
public static class KeyRingProtection
{
    private static readonly XNamespace DataProtectionNamespace = "http://schemas.asp.net/2015/03/dataProtection";
    private static readonly XName EncryptedSecretElementName = DataProtectionNamespace + "encryptedSecret";
    private static readonly XName DecryptorTypeAttributeName = "decryptorType";
    private static readonly XName RequiresEncryptionAttributeName = DataProtectionNamespace + "requiresEncryption";

    public static Task<int> RunAsync(IServiceProvider services, CancellationToken cancellationToken = default) =>
        ProtectAsync(
            services.GetRequiredService<IDbContextFactory<NocturneDbContext>>(),
            services.GetRequiredService<KeyRingSecret>(),
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(KeyRingProtection)),
            cancellationToken);

    /// <returns>The number of keys this pass encrypted.</returns>
    /// <exception cref="InvalidOperationException">
    /// The stored key ring holds an encrypted key, and the secret is not set or does not decrypt it,
    /// or a stored key is damaged.
    /// </exception>
    public static async Task<int> ProtectAsync(
        IDbContextFactory<NocturneDbContext> contexts,
        KeyRingSecret secret,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var keys = (await db.DataProtectionKeys.ToListAsync(cancellationToken))
            .Where(row => !string.IsNullOrEmpty(row.Xml))
            .Select(row => (Row: row, Element: Parse(row.Xml!, secret)))
            .ToList();

        var encryptedSecrets = keys.SelectMany(key => key.Element.Descendants(EncryptedSecretElementName)).ToList();
        var unencrypted = keys.Where(key => SecretsOf(key.Element).Any()).ToList();

        if (!secret.IsConfigured)
        {
            if (encryptedSecrets.Count > 0)
            {
                throw new InvalidOperationException(KeyRingSecret.NotSetMessage);
            }

            logger.LogWarning(
                "{Setting} is not set, so the Data Protection key ring is stored unencrypted in the database. "
                + "Anyone with the database or a backup of it can read the TOTP secrets, the sign-in provider (OIDC) client secrets and the peer signing key. "
                + "Give {Setting} a value and restart to encrypt it.",
                ServiceNames.ConfigKeys.DataProtectionKey, ServiceNames.ConfigKeys.DataProtectionKey);
            return 0;
        }

        var encryption = new KeyRingXmlEncryption(secret);
        foreach (var encryptedSecret in encryptedSecrets)
        {
            try
            {
                encryption.Decrypt(encryptedSecret.Elements().Single());
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or XmlException or InvalidOperationException)
            {
                throw new InvalidOperationException(KeyRingSecret.WrongSecretMessage, ex);
            }
        }

        if (unencrypted.Count == 0)
        {
            return 0;
        }

        foreach (var (row, element) in unencrypted)
        {
            foreach (var plaintext in SecretsOf(element).ToList())
            {
                var encrypted = encryption.Encrypt(plaintext);
                plaintext.ReplaceWith(new XElement(
                    EncryptedSecretElementName,
                    new XAttribute(DecryptorTypeAttributeName, encrypted.DecryptorType.AssemblyQualifiedName!),
                    encrypted.EncryptedElement));
            }

            row.Xml = element.ToString(SaveOptions.DisableFormatting);
        }

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Encrypted {Count} Data Protection key(s) with {Setting}.",
            unencrypted.Count, ServiceNames.ConfigKeys.DataProtectionKey);

        return unencrypted.Count;
    }

    private static XElement Parse(string xml, KeyRingSecret secret)
    {
        try
        {
            return XElement.Parse(xml);
        }
        catch (XmlException ex)
        {
            throw new InvalidOperationException(
                secret.IsConfigured ? KeyRingSecret.WrongSecretMessage : KeyRingSecret.NotSetMessage, ex);
        }
    }

    private static IEnumerable<XElement> SecretsOf(XElement key) =>
        key.Descendants().Where(element =>
            element.Attribute(RequiresEncryptionAttributeName) is { } attribute && XmlConvert.ToBoolean(attribute.Value));
}
