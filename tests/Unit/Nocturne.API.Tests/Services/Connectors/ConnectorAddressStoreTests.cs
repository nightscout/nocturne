using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Shared.Services;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// The path or query of an address can be the credential, so the configuration holds only its shown
/// form and the full address is stored encrypted, read back in full by every reader.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorAddressStoreTests
{
    private const string Url = "https://mine.example/s3cr3t/?token=synthetic-token";
    private const string RealtimeUrl = "http://live.example:8443";
    private const string PreviousCiphertext = "previous-key:http://live.example:8443/s3cr3t";

    private static readonly ConnectorAddresses Addresses =
        ConnectorAddresses.Of(ConnectorConfigurationService.GenerateSchemaFromType(typeof(NightscoutConnectorConfiguration)));

    [Fact]
    public void Seal_stores_each_address_encrypted_and_its_shown_form_in_the_configuration()
    {
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(), Addresses, Configuration(new { url = Url, realtimeUrl = RealtimeUrl, maxCount = 7 }));

        var configuration = JsonDocument.Parse(configurationJson).RootElement;
        configuration.GetProperty("url").GetString().Should().Be("mine.example/…");
        configuration.GetProperty("realtimeUrl").GetString().Should().Be("live.example:8443");
        configuration.GetProperty("maxCount").GetInt32().Should().Be(7);
        SecretMap.Parse(encryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + Url,
            ["realtimeUrl"] = MarkingSecrets.Mark + RealtimeUrl,
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Seal_leaves_a_blank_address_blank_and_stores_no_ciphertext_for_it(string realtimeUrl)
    {
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(), Addresses, Configuration(new { url = Url, realtimeUrl }));

        JsonDocument.Parse(configurationJson).RootElement.GetProperty("realtimeUrl").GetString().Should().Be(realtimeUrl);
        SecretMap.Parse(encryptedAddressesJson).Keys.Should().Equal("url");
    }

    [Fact]
    public void Seal_leaves_an_address_that_is_not_a_string_as_it_is()
    {
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(), Addresses, Configuration(new { url = Url, realtimeUrl = 5 }));

        JsonDocument.Parse(configurationJson).RootElement.GetProperty("realtimeUrl").GetInt32().Should().Be(5);
        SecretMap.Parse(encryptedAddressesJson).Keys.Should().Equal("url");
    }

    [Fact]
    public void Seal_of_a_configuration_with_no_address_stores_it_as_it_is()
    {
        var configuration = Configuration(new { maxCount = 7 });

        ConnectorAddressStore.Seal(new MarkingSecrets(), Addresses, configuration)
            .Should().Be((configuration.RootElement.GetRawText(), (string?)null));
    }

    [Fact]
    public void Seal_without_encryption_stores_an_address_with_nothing_after_its_origin_as_it_is()
    {
        var configuration = Configuration(new { url = RealtimeUrl });

        ConnectorAddressStore.Seal(new MarkingSecrets(configured: false), Addresses, configuration)
            .Should().Be((configuration.RootElement.GetRawText(), (string?)null));
    }

    [Theory]
    [InlineData("https://mine.example/s3cr3t")]
    [InlineData("https://mine.example/?token=synthetic-token")]
    public void Seal_without_encryption_refuses_an_address_with_a_hidden_part(string realtimeUrl)
    {
        var seal = () => ConnectorAddressStore.Seal(
            new MarkingSecrets(configured: false), Addresses, Configuration(new { url = RealtimeUrl, realtimeUrl }));

        seal.Should().Throw<SecretEncryptionNotConfiguredException>();
    }

    [Fact]
    public void Seal_stores_a_carried_ciphertext_as_it_is_beside_the_addresses_it_encrypts()
    {
        var (_, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(), Addresses, Configuration(new { url = Url, realtimeUrl = "" }),
            [new UnreadableAddress("realtimeUrl", PreviousCiphertext)]);

        SecretMap.Parse(encryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + Url,
            ["realtimeUrl"] = PreviousCiphertext,
        });
    }

    [Fact]
    public void Seal_stores_a_named_address_in_place_of_its_carried_ciphertext()
    {
        var (_, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(), Addresses, Configuration(new { url = Url, realtimeUrl = RealtimeUrl }),
            [new UnreadableAddress("realtimeUrl", PreviousCiphertext)]);

        SecretMap.Parse(encryptedAddressesJson)["realtimeUrl"].Should().Be(MarkingSecrets.Mark + RealtimeUrl);
    }

    [Fact]
    public void Seal_of_a_configuration_with_no_address_still_stores_a_carried_ciphertext()
    {
        var configuration = Configuration(new { maxCount = 7 });

        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(), Addresses, configuration, [new UnreadableAddress("realtimeUrl", PreviousCiphertext)]);

        configurationJson.Should().Be(configuration.RootElement.GetRawText());
        SecretMap.Parse(encryptedAddressesJson).Should().BeEquivalentTo(
            new Dictionary<string, string> { ["realtimeUrl"] = PreviousCiphertext });
    }

    [Fact]
    public void Seal_without_encryption_still_stores_a_carried_ciphertext()
    {
        var (_, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(configured: false), Addresses, Configuration(new { url = RealtimeUrl }),
            [new UnreadableAddress("realtimeUrl", PreviousCiphertext)]);

        SecretMap.Parse(encryptedAddressesJson).Should().BeEquivalentTo(
            new Dictionary<string, string> { ["realtimeUrl"] = PreviousCiphertext });
    }

    [Fact]
    public void An_unreadable_address_gives_its_key_and_never_its_ciphertext_as_text()
    {
        new UnreadableAddress("realtimeUrl", PreviousCiphertext).ToString().Should().Be("realtimeUrl");
    }

    [Fact]
    public void Reveal_gives_each_sealed_address_in_full()
    {
        var encryption = new MarkingSecrets();
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            encryption, Addresses, Configuration(new { url = Url, realtimeUrl = RealtimeUrl, maxCount = 7 }));

        var revealed = ConnectorAddressStore.Reveal(encryption, Addresses, configurationJson, encryptedAddressesJson, out _).RootElement;

        revealed.GetProperty("url").GetString().Should().Be(Url);
        revealed.GetProperty("realtimeUrl").GetString().Should().Be(RealtimeUrl);
        revealed.GetProperty("maxCount").GetInt32().Should().Be(7);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    public void Reveal_of_a_row_with_no_ciphertext_blanks_and_names_the_address(string? ciphertexts)
    {
        var stored = JsonSerializer.Serialize(new { url = Url });

        using var revealed = ConnectorAddressStore.Reveal(new MarkingSecrets(), Addresses, stored, ciphertexts, out var unreadable);

        revealed.RootElement.GetProperty("url").GetString().Should().BeEmpty();
        unreadable.Should().Equal("url");
    }

    [Fact]
    public void Reveal_blanks_an_address_that_does_not_decrypt_and_names_it_rather_than_reading_the_shown_form()
    {
        var stored = JsonSerializer.Serialize(new { url = "mine.example/…", realtimeUrl = "live.example:8443" });
        var encrypted = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["url"] = "not-a-ciphertext",
            ["realtimeUrl"] = MarkingSecrets.Mark + RealtimeUrl,
        });

        var revealed = ConnectorAddressStore.Reveal(new MarkingSecrets(), Addresses, stored, encrypted, out var unreadable).RootElement;

        revealed.GetProperty("url").GetString().Should().BeEmpty();
        revealed.GetProperty("realtimeUrl").GetString().Should().Be(RealtimeUrl);
        unreadable.Should().Equal("url");
    }

    [Fact]
    public void Reveal_names_no_address_when_every_ciphertext_decrypts()
    {
        var encryption = new MarkingSecrets();
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            encryption, Addresses, Configuration(new { url = Url }));

        ConnectorAddressStore.Reveal(encryption, Addresses, configurationJson, encryptedAddressesJson, out var unreadable).Dispose();

        unreadable.Should().BeEmpty();
    }

    [Fact]
    public void Reveal_decrypts_each_ciphertext_once()
    {
        var encryption = new Mock<ISecretEncryptionService>();
        string? plaintext = Url;
        encryption.Setup(e => e.TryDecrypt("ciphertext", out plaintext)).Returns(true);
        var encrypted = JsonSerializer.Serialize(new Dictionary<string, string> { ["url"] = "ciphertext" });

        ConnectorAddressStore.Reveal(encryption.Object, Addresses, JsonSerializer.Serialize(new { url = "mine.example/…" }), encrypted, out _)
            .RootElement.GetProperty("url").GetString().Should().Be(Url);

        encryption.Verify(e => e.TryDecrypt(It.IsAny<string?>(), out plaintext), Times.Once);
        encryption.Verify(e => e.Decrypt(It.IsAny<string>()), Times.Never);
        encryption.Verify(e => e.CanDecrypt(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void Reveal_keeps_the_configuration_value_of_an_empty_ciphertext_which_the_instance_key_service_decrypts_to_nothing()
    {
        var encryption = new SecretEncryptionService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [ServiceNames.ConfigKeys.InstanceKey] = "test-instance-key" })
                .Build(),
            NullLogger<SecretEncryptionService>.Instance);
        var stored = JsonSerializer.Serialize(new { url = "mine.example/…", realtimeUrl = "live.example:8443" });
        var encrypted = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["url"] = encryption.Encrypt(Url),
            ["realtimeUrl"] = "",
        });

        var revealed = ConnectorAddressStore.Reveal(encryption, Addresses, stored, encrypted, out var unreadable).RootElement;

        revealed.GetProperty("url").GetString().Should().Be(Url);
        revealed.GetProperty("realtimeUrl").GetString().Should().Be("live.example:8443");
        unreadable.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "http://mine.example:1337", true)]
    [InlineData(false, "http://mine.example:1337", false)]
    [InlineData(false, "https://mine.example/synthetic-token", true)]
    [InlineData(true, "mine.example/…", true)]
    public void Reveal_allows_only_plain_origins_without_a_key(bool configured, string url, bool isUnreadable)
    {
        var stored = JsonSerializer.Serialize(new { url, realtimeUrl = "", maxCount = 7 });
        using var revealed = ConnectorAddressStore.Reveal(
            new MarkingSecrets(configured), Addresses, stored, null, out var unreadable);

        revealed.RootElement.GetProperty("url").GetString().Should().Be(isUnreadable ? "" : url);
        revealed.RootElement.GetProperty("realtimeUrl").GetString().Should().BeEmpty();
        revealed.RootElement.GetProperty("maxCount").GetInt32().Should().Be(7);
        unreadable.Should().BeEquivalentTo(isUnreadable ? ["url"] : Array.Empty<string>());
    }

    private static JsonDocument Configuration(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value));
}
