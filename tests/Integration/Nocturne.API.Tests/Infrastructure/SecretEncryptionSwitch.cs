using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Auth;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// Takes the instance key away from the host's secret encryption while a test holds
/// <see cref="Unconfigured"/>, as an instance that never set one behaves: it encrypts and decrypts
/// nothing and throws <see cref="SecretEncryptionNotConfiguredException"/>.
/// </summary>
public sealed class SecretEncryptionSwitch
{
    private volatile bool _off;

    /// <summary>Leaves encryption unconfigured until the returned scope is disposed.</summary>
    public IDisposable Unconfigured()
    {
        _off = true;
        return new Restore(this);
    }

    private sealed class Restore(SecretEncryptionSwitch owner) : IDisposable
    {
        public void Dispose() => owner._off = false;
    }

    /// <summary>Wraps the registered secret encryption so every call reads the switch.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<SecretEncryptionSwitch>();
        var inner = services.Last(d => d.ServiceType == typeof(ISecretEncryptionService));
        services.Remove(inner);
        services.Add(ServiceDescriptor.Describe(
            typeof(ISecretEncryptionService),
            sp => new Switched(
                (ISecretEncryptionService)(inner.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!)),
                sp.GetRequiredService<SecretEncryptionSwitch>()),
            inner.Lifetime));
    }

    private sealed class Switched(ISecretEncryptionService inner, SecretEncryptionSwitch gate) : ISecretEncryptionService
    {
        public bool IsConfigured => !gate._off && inner.IsConfigured;

        public string Encrypt(string plaintext) => Live().Encrypt(plaintext);

        public string Decrypt(string ciphertext) => Live().Decrypt(ciphertext);

        public bool CanDecrypt(string? ciphertext) => IsConfigured && inner.CanDecrypt(ciphertext);

        public bool TryDecrypt(string? ciphertext, [NotNullWhen(true)] out string? plaintext)
        {
            plaintext = null;
            return IsConfigured && inner.TryDecrypt(ciphertext, out plaintext);
        }

        public Dictionary<string, string> EncryptSecrets(Dictionary<string, string> secrets) => Live().EncryptSecrets(secrets);

        public Dictionary<string, string> DecryptSecrets(Dictionary<string, string> encryptedSecrets) =>
            Live().DecryptSecrets(encryptedSecrets);

        private ISecretEncryptionService Live() =>
            gate._off ? throw new SecretEncryptionNotConfiguredException() : inner;
    }
}
