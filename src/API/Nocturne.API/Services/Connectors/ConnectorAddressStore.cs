using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Connectors.Nightscout.Services;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// How a connector's full addresses (<see cref="ConnectorAddresses"/>) are stored: each as ciphertext
/// by its configuration key in the <c>encrypted_addresses</c> column, through
/// <see cref="ISecretEncryptionService"/>, while the configuration holds its
/// <see cref="NightscoutAddress.Shown"/> form. A row with no ciphertext for an address still holds
/// it in the configuration, as every row did before the column, and reads it from there.
/// </summary>
public static class ConnectorAddressStore
{
    /// <summary>
    /// The configuration and encrypted addresses that store <paramref name="configuration"/>. With
    /// encryption not configured, an address with nothing after its origin
    /// (<see cref="NightscoutAddress.HoldsOnlyOrigin"/>) is stored as it is, since its shown form
    /// drops the scheme and it hides nothing.
    /// </summary>
    /// <exception cref="SecretEncryptionNotConfiguredException">
    /// Encryption is not configured and an address holds more than its origin.
    /// </exception>
    public static (string ConfigurationJson, string? EncryptedAddressesJson) Seal(
        ISecretEncryptionService encryption, ConnectorAddresses addresses, JsonDocument configuration)
    {
        var named = addresses.Named(configuration);
        var configurationJson = configuration.RootElement.GetRawText();
        if (named.Count == 0)
            return (configurationJson, null);

        if (!encryption.IsConfigured)
        {
            return named.Values.All(NightscoutAddress.HoldsOnlyOrigin)
                ? (configurationJson, null)
                : throw new SecretEncryptionNotConfiguredException();
        }

        return (addresses.Shown(configuration).RootElement.GetRawText(),
            JsonSerializer.Serialize(encryption.EncryptSecrets(named)));
    }

    /// <summary>
    /// <paramref name="configurationJson"/> with each address <paramref name="encryptedAddressesJson"/>
    /// holds decrypted in place of its shown form. An address whose ciphertext does not decrypt keeps
    /// what the configuration holds; <see cref="Decrypts"/> tells when one does not.
    /// </summary>
    public static JsonDocument Reveal(
        ISecretEncryptionService encryption, string configurationJson, string? encryptedAddressesJson)
    {
        var ciphertexts = Ciphertexts(encryptedAddressesJson);
        if (ciphertexts.Count == 0 || JsonNode.Parse(configurationJson) is not JsonObject configuration)
            return JsonDocument.Parse(configurationJson);

        foreach (var (key, ciphertext) in ciphertexts)
        {
            if (ciphertext.Length > 0 && encryption.CanDecrypt(ciphertext))
                configuration[key] = encryption.Decrypt(ciphertext);
        }

        return JsonDocument.Parse(configuration.ToJsonString());
    }

    /// <summary>Whether every address <paramref name="encryptedAddressesJson"/> holds decrypts.</summary>
    public static bool Decrypts(ISecretEncryptionService encryption, string? encryptedAddressesJson) =>
        Ciphertexts(encryptedAddressesJson).Values.All(encryption.CanDecrypt);

    /// <summary>The ciphertext of each address <paramref name="encryptedAddressesJson"/> holds, by key.</summary>
    public static Dictionary<string, string> Ciphertexts(string? encryptedAddressesJson) =>
        string.IsNullOrEmpty(encryptedAddressesJson)
            ? []
            : JsonSerializer.Deserialize<Dictionary<string, string>>(encryptedAddressesJson) ?? [];
}
