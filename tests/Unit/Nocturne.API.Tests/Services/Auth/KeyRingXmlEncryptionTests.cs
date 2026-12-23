using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// The key ring as Data Protection itself writes and reads it through
/// <see cref="ServiceCollectionExtensions.PersistKeysToNocturneDb"/>, over an in-memory store so
/// two providers can share it as two processes share the database.
/// </summary>
public class KeyRingXmlEncryptionTests
{
    private const string Secret = "first-data-protection-secret-0123456789abcdef";
    private static readonly XNamespace DataProtectionNamespace = "http://schemas.asp.net/2015/03/dataProtection";

    private readonly MemoryRepository _store = new();

    [Fact]
    public void A_key_is_stored_encrypted_and_decrypts_in_a_fresh_provider()
    {
        var payload = Protector(Secret).Protect([1, 2, 3, 4]);

        var stored = _store.GetAllElements().Should().ContainSingle().Subject;
        stored.Descendants(DataProtectionNamespace + "encryptedSecret").Should().ContainSingle();
        stored.Descendants("masterKey").Should().BeEmpty();

        Protector(Secret).Unprotect(payload).Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public void A_key_written_by_a_later_release_still_decrypts()
    {
        var payload = Protector(Secret).Protect([5, 6]);
        _store.Rewrite(xml => Regex.Replace(
            xml, @"Nocturne\.Infrastructure\.Data, Version=[0-9.]+", "Nocturne.Infrastructure.Data, Version=99.0.0.0"));
        _store.GetAllElements().Single().ToString().Should().Contain("Version=99.0.0.0");

        Protector(Secret).Unprotect(payload).Should().Equal(5, 6);
    }

    [Fact]
    public void A_key_sealed_by_the_release_that_added_the_secret_still_opens()
    {
        const string sealedByThatRelease =
            "2vaLUQ39wLL8/oEti9STvRmzkIFGck1YJmSo3LMT21is1LV64c2kr5+g4kIZU+d/UyZ4N4Q2TK+AnDqw5B08DODyBGvPEfau8cW3pU+7"
            + "CvdbTV2E9DcwPjzhtQxpHzFb4zS+LPtMN7siyS0dYP9wm5AxSg==";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ServiceNames.ConfigKeys.DataProtectionKey] = Secret })
            .Build();

        var opened = new KeyRingXmlEncryption(new KeyRingSecret(configuration))
            .Decrypt(new XElement("sealed", sealedByThatRelease));

        opened.ToString(SaveOptions.DisableFormatting).Should().Be(
            "<masterKey><value>a key sealed by the release that added the secret</value></masterKey>");
    }

    [Fact]
    public void Another_secret_cannot_read_the_key()
    {
        var payload = Protector(Secret).Protect([7]);

        var read = () => Protector("another-data-protection-secret-0123456789abcd").Unprotect(payload);

        read.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Without_the_secret_a_key_is_stored_as_before()
    {
        var payload = Protector(secret: null).Protect([8]);

        _store.GetAllElements().Should().ContainSingle().Which.Descendants("masterKey").Should().ContainSingle();
        Protector(secret: null).Unprotect(payload).Should().Equal(8);
    }

    private IDataProtector Protector(string? secret)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServiceNames.ConfigKeys.DataProtectionKey] = secret,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDbContextFactory<NocturneDbContext>(options => options.UseNpgsql("Host=unused"));
        services.AddSingleton<KeyRingSecret>();
        services.AddDataProtection().SetApplicationName("Nocturne").PersistKeysToNocturneDb();
        services.Configure<KeyManagementOptions>(options => options.XmlRepository = _store);

        return services.BuildServiceProvider()
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(TotpSecretProtection.Purpose);
    }

    private sealed class MemoryRepository : IXmlRepository
    {
        private readonly List<string> _elements = [];

        public IReadOnlyCollection<XElement> GetAllElements() => [.. _elements.Select(XElement.Parse)];

        public void StoreElement(XElement element, string friendlyName) =>
            _elements.Add(element.ToString(SaveOptions.DisableFormatting));

        public void Rewrite(Func<string, string> change)
        {
            for (var i = 0; i < _elements.Count; i++)
                _elements[i] = change(_elements[i]);
        }
    }
}
