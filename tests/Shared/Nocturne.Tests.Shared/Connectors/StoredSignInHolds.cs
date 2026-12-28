using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
///     The stored sign-in holds of one tenant, by connector. Each <see cref="Open"/> gives the hold as
///     another scope, process or instance sees it: only what is stored carries over.
/// </summary>
public sealed class StoredSignInHolds(TimeProvider? time = null, bool encrypts = true)
{
    /// <summary>What the configuration row holds, by connector name.</summary>
    public Dictionary<string, JsonNode> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised by each write of a hold.</summary>
    public Exception? WriteFailure { get; set; }

    public ConnectorSignInHold Open()
    {
        var rows = new Mock<IConnectorConfigurationRepository>();
        rows.Setup(r => r.GetVendorStateAsync(It.IsAny<string>(), ConnectorVendorStateKeys.SignInHold, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string connector, string _, CancellationToken _) => Rows.GetValueOrDefault(connector)?.DeepClone());
        rows.Setup(r => r.SetVendorStateAsync(
                It.IsAny<string>(), ConnectorVendorStateKeys.SignInHold, It.IsAny<JsonNode>(), It.IsAny<CancellationToken>()))
            .Returns((string connector, string _, JsonNode value, CancellationToken _) =>
            {
                if (WriteFailure is { } failure)
                    return Task.FromException<bool>(failure);
                Rows[connector] = JsonNode.Parse(value.ToJsonString())!;
                return Task.FromResult(true);
            });
        rows.Setup(r => r.RemoveVendorStateAsync(It.IsAny<string>(), ConnectorVendorStateKeys.SignInHold, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string connector, string _, CancellationToken _) => Rows.Remove(connector));

        return new ConnectorSignInHold(
            rows.Object, new SaltedSecrets(encrypts), time ?? TimeProvider.System, NullLogger<ConnectorSignInHold>.Instance);
    }

    /// <summary>Reversible, and like the real cipher never the same twice for one text.</summary>
    private sealed class SaltedSecrets(bool configured) : ISecretEncryptionService
    {
        public bool IsConfigured => configured;

        public string Encrypt(string plaintext) =>
            configured
                ? Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Guid.NewGuid():N}{plaintext}"))
                : throw new SecretEncryptionNotConfiguredException();

        public string Decrypt(string ciphertext) =>
            Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext))[32..];

        public bool CanDecrypt(string? ciphertext) => TryDecrypt(ciphertext, out _);

        public bool TryDecrypt(string? ciphertext, [NotNullWhen(true)] out string? plaintext)
        {
            try
            {
                plaintext = Decrypt(ciphertext ?? string.Empty);
                return true;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                plaintext = null;
                return false;
            }
        }

        public Dictionary<string, string> EncryptSecrets(Dictionary<string, string> secrets) =>
            secrets.ToDictionary(s => s.Key, s => Encrypt(s.Value));

        public Dictionary<string, string> DecryptSecrets(Dictionary<string, string> encryptedSecrets) =>
            encryptedSecrets.ToDictionary(s => s.Key, s => Decrypt(s.Value));
    }
}
