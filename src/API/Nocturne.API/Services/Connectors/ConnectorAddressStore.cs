using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Connectors;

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
    /// The configuration and encrypted addresses that store <paramref name="configuration"/>, each
    /// address in its <see cref="NightscoutAddress.StoredForm"/>. With encryption not configured, an
    /// address with nothing after its origin (<see cref="NightscoutAddress.HoldsOnlyOrigin"/>) is
    /// stored as it is, since its shown form drops the scheme and it hides nothing. Each
    /// <paramref name="carried"/> ciphertext is stored again as it is, never decrypted, unless the
    /// configuration names that address.
    /// </summary>
    /// <exception cref="SecretEncryptionNotConfiguredException">
    /// Encryption is not configured and an address holds more than its origin.
    /// </exception>
    public static (string ConfigurationJson, string? EncryptedAddressesJson) Seal(
        ISecretEncryptionService encryption, ConnectorAddresses addresses, JsonDocument configuration,
        IReadOnlyCollection<UnreadableAddress>? carried = null)
    {
        configuration = addresses.Stored(configuration);
        var named = addresses.Named(configuration);
        var configurationJson = configuration.RootElement.GetRawText();
        if (named.Count == 0)
            return (configurationJson, WithCarried([], named, carried));

        if (!encryption.IsConfigured)
        {
            return named.Values.All(NightscoutAddress.HoldsOnlyOrigin)
                ? (configurationJson, WithCarried([], named, carried))
                : throw new SecretEncryptionNotConfiguredException();
        }

        return (addresses.Shown(configuration).RootElement.GetRawText(),
            WithCarried(encryption.EncryptSecrets(named), named, carried));
    }

    private static string? WithCarried(
        Dictionary<string, string> ciphertexts, Dictionary<string, string> named, IReadOnlyCollection<UnreadableAddress>? carried)
    {
        foreach (var address in carried ?? [])
        {
            if (!named.ContainsKey(address.Key))
                ciphertexts[address.Key] = address.Ciphertext;
        }

        return ciphertexts.Count == 0 ? null : JsonSerializer.Serialize(ciphertexts);
    }

    /// <summary>
    /// <paramref name="configurationJson"/> with each address <paramref name="encryptedAddressesJson"/>
    /// holds decrypted in place of its shown form. An address whose ciphertext does not decrypt is
    /// blank, as an undecryptable secret reads, and is named in <paramref name="unreadable"/>: the
    /// configuration's value is read only for an address that has no ciphertext.
    /// </summary>
    public static JsonDocument Reveal(
        ISecretEncryptionService encryption, string configurationJson, string? encryptedAddressesJson,
        out IReadOnlyList<string> unreadable)
    {
        var decrypted = encryption.DecryptEach(encryptedAddressesJson);
        var undecryptable = decrypted.Where(entry => entry.Value is null).Select(entry => entry.Key).ToList();
        unreadable = undecryptable;
        if (decrypted.Count == 0 || JsonNode.Parse(configurationJson) is not JsonObject configuration)
            return JsonDocument.Parse(configurationJson);

        foreach (var (key, address) in decrypted)
        {
            if (address is null)
                configuration[key] = "";
            else if (address.Length > 0)
                configuration[key] = address;
        }

        return JsonDocument.Parse(configuration.ToJsonString());
    }
}
