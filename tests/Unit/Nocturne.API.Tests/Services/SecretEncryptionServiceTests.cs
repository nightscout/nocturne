using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Shared.Services;

namespace Nocturne.API.Tests.Services;

public class SecretEncryptionServiceTests
{
    private static SecretEncryptionService Service(string? instanceKey)
    {
        var values = new Dictionary<string, string?>();
        if (instanceKey is not null)
            values[ServiceNames.ConfigKeys.InstanceKey] = instanceKey;

        return new SecretEncryptionService(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            NullLogger<SecretEncryptionService>.Instance);
    }

    [Fact]
    public void Encrypt_WithoutAnInstanceKey_ThrowsTheNotConfiguredException()
    {
        var service = Service(null);

        service.IsConfigured.Should().BeFalse();
        var encrypt = () => service.Encrypt("secret");

        encrypt.Should().Throw<SecretEncryptionNotConfiguredException>();
    }

    [Fact]
    public void Decrypt_WithoutAnInstanceKey_ThrowsTheNotConfiguredException()
    {
        var decrypt = () => Service(null).Decrypt("AAAA");

        decrypt.Should().Throw<SecretEncryptionNotConfiguredException>();
    }

    [Fact]
    public void EncryptSecrets_WithoutAnInstanceKey_ThrowsTheNotConfiguredException()
    {
        var encrypt = () => Service(null).EncryptSecrets(new Dictionary<string, string> { ["password"] = "p" });

        encrypt.Should().Throw<SecretEncryptionNotConfiguredException>();
    }

    [Fact]
    public void WithAnInstanceKey_ARoundTripSucceeds()
    {
        var service = Service("test-instance-key");

        service.Decrypt(service.Encrypt("secret")).Should().Be("secret");
    }
}
