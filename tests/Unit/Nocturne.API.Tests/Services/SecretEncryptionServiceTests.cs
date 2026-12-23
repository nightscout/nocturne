using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services;

public class SecretEncryptionServiceTests
{
    private static SecretEncryptionService Service(string? instanceKey, ILogger<SecretEncryptionService>? logger = null)
    {
        var values = new Dictionary<string, string?>();
        if (instanceKey is not null)
            values[ServiceNames.ConfigKeys.InstanceKey] = instanceKey;

        return new SecretEncryptionService(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            logger ?? NullLogger<SecretEncryptionService>.Instance);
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

    [Fact]
    public void ASecretStoredByAnEarlierReleaseStillDecrypts()
    {
        Service("test-instance-key")
            .Decrypt("7/KmYz/X8v9/ngvva3QsXaj88ejfZaXic9YI4OzCT9bGb7ODOyS0QxIWE7xGzBo9NcIElBMAVDPssw+ADQ==")
            .Should().Be("a secret stored before the change");
    }

    [Fact]
    public void TryDecrypt_GivesThePlaintextOfCiphertextFromTheSameKeyOnly()
    {
        var service = Service("test-instance-key");
        var ciphertext = service.Encrypt("secret");

        service.TryDecrypt(ciphertext, out var plaintext).Should().BeTrue();
        plaintext.Should().Be("secret");
        service.TryDecrypt("", out var empty).Should().BeTrue();
        empty.Should().BeEmpty();
        service.TryDecrypt(null, out var none).Should().BeTrue();
        none.Should().BeEmpty();
        Service("another-key").TryDecrypt(ciphertext, out var otherKey).Should().BeFalse();
        otherKey.Should().BeNull();
        service.TryDecrypt("not base64!", out _).Should().BeFalse();
        service.TryDecrypt(Convert.ToBase64String(new byte[4]), out _).Should().BeFalse();
        Service(null).TryDecrypt(ciphertext, out var unconfigured).Should().BeFalse();
        unconfigured.Should().BeNull();
    }

    [Theory]
    [InlineData("another-key")]
    [InlineData(null)]
    public void DecryptSecrets_GivesEmptyAndOneWarningForEachEntryItCannotDecrypt(string? instanceKey)
    {
        var log = new ListLogger<SecretEncryptionService>();
        var service = Service(instanceKey, log);
        log.Entries.Clear();
        log.Properties.Clear();

        var decrypted = service.DecryptSecrets(new Dictionary<string, string>
        {
            ["password"] = Service("test-instance-key").Encrypt("p"),
            ["unset"] = "",
        });

        decrypted.Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "", ["unset"] = "" });
        log.WarningEvents.Should().ContainSingle().Which.Properties["Key"].Should().Be("password");
    }

    [Fact]
    public void DecryptSecrets_GivesThePlaintextOfEachEntryWithoutAWarning()
    {
        var log = new ListLogger<SecretEncryptionService>();
        var service = Service("test-instance-key", log);

        var decrypted = service.DecryptSecrets(new Dictionary<string, string> { ["password"] = service.Encrypt("p"), ["unset"] = "" });

        decrypted.Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "p", ["unset"] = "" });
        log.Warnings.Should().BeEmpty();
    }
}
