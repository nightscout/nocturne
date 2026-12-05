using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Constants;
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
        ConnectorAddressStore.Ciphertexts(encryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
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
        ConnectorAddressStore.Ciphertexts(encryptedAddressesJson).Keys.Should().Equal("url");
    }

    [Fact]
    public void Seal_leaves_an_address_that_is_not_a_string_as_it_is()
    {
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            new MarkingSecrets(), Addresses, Configuration(new { url = Url, realtimeUrl = 5 }));

        JsonDocument.Parse(configurationJson).RootElement.GetProperty("realtimeUrl").GetInt32().Should().Be(5);
        ConnectorAddressStore.Ciphertexts(encryptedAddressesJson).Keys.Should().Equal("url");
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
    public void Reveal_gives_each_sealed_address_in_full()
    {
        var encryption = new MarkingSecrets();
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            encryption, Addresses, Configuration(new { url = Url, realtimeUrl = RealtimeUrl, maxCount = 7 }));

        var revealed = ConnectorAddressStore.Reveal(encryption, configurationJson, encryptedAddressesJson).RootElement;

        revealed.GetProperty("url").GetString().Should().Be(Url);
        revealed.GetProperty("realtimeUrl").GetString().Should().Be(RealtimeUrl);
        revealed.GetProperty("maxCount").GetInt32().Should().Be(7);
    }

    [Fact]
    public void Reveal_of_a_row_with_no_ciphertext_gives_the_configuration_as_stored()
    {
        var stored = JsonSerializer.Serialize(new { url = Url });

        ConnectorAddressStore.Reveal(new MarkingSecrets(), stored, null).RootElement.GetProperty("url").GetString()
            .Should().Be(Url);
    }

    [Fact]
    public void Reveal_keeps_the_configuration_value_of_an_address_that_does_not_decrypt_and_Decrypts_says_so()
    {
        var stored = JsonSerializer.Serialize(new { url = "mine.example/…", realtimeUrl = "live.example:8443" });
        var encrypted = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["url"] = "not-a-ciphertext",
            ["realtimeUrl"] = MarkingSecrets.Mark + RealtimeUrl,
        });
        var encryption = new MarkingSecrets();

        var revealed = ConnectorAddressStore.Reveal(encryption, stored, encrypted).RootElement;

        revealed.GetProperty("url").GetString().Should().Be("mine.example/…");
        revealed.GetProperty("realtimeUrl").GetString().Should().Be(RealtimeUrl);
        ConnectorAddressStore.Decrypts(encryption, encrypted).Should().BeFalse();
        ConnectorAddressStore.Decrypts(encryption, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["realtimeUrl"] = MarkingSecrets.Mark + RealtimeUrl,
        })).Should().BeTrue();
        ConnectorAddressStore.Decrypts(encryption, null).Should().BeTrue();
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

        var revealed = ConnectorAddressStore.Reveal(encryption, stored, encrypted).RootElement;

        revealed.GetProperty("url").GetString().Should().Be(Url);
        revealed.GetProperty("realtimeUrl").GetString().Should().Be("live.example:8443");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    public void Ciphertexts_of_a_column_holding_no_map_is_empty(string? encryptedAddressesJson)
    {
        ConnectorAddressStore.Ciphertexts(encryptedAddressesJson).Should().BeEmpty();
    }

    private static JsonDocument Configuration(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value));
}
