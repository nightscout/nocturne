using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;

namespace Nocturne.Infrastructure.Data.Security;

/// <summary>
/// Encrypts the secret parts of each Data Protection key with <see cref="KeyRingSecret"/>.
/// </summary>
/// <remarks>
/// Data Protection writes this type's name into every key it encrypts, and to decrypt one it
/// creates the type from that name through the constructor that takes the service provider. Never
/// rename or move it.
/// </remarks>
public sealed class KeyRingXmlEncryption : IXmlEncryptor, IXmlDecryptor
{
    private static readonly XName SealedElementName = "sealed";

    private readonly KeyRingSecret _secret;

    public KeyRingXmlEncryption(IServiceProvider services)
        : this(services.GetRequiredService<KeyRingSecret>())
    {
    }

    internal KeyRingXmlEncryption(KeyRingSecret secret)
    {
        _secret = secret;
    }

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        return new EncryptedXmlInfo(
            new XElement(SealedElementName, Convert.ToBase64String(_secret.Seal(plaintext))),
            typeof(KeyRingXmlEncryption));
    }

    public XElement Decrypt(XElement encryptedElement) =>
        XElement.Parse(Encoding.UTF8.GetString(_secret.Open(Convert.FromBase64String(encryptedElement.Value))));
}
