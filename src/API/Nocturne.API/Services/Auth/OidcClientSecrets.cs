using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.API.Services.Auth;

/// <summary>The Data Protection wrapping of the client secrets in <c>oidc_providers</c>.</summary>
internal sealed class OidcClientSecrets(IDataProtectionProvider dataProtection)
{
    private readonly IDataProtector _protector =
        dataProtection.CreateProtector("Nocturne.API.Services.Auth.OidcProviderService.ClientSecret.v1");

    public byte[] Protect(string secret) => _protector.Protect(Encoding.UTF8.GetBytes(secret));

    /// <summary>
    /// How the header of a protected payload (<see cref="TotpSecretProtection.IsProtectedPayload"/>) reads as text.
    /// </summary>
    private const string PayloadReadAsText = "\t\uFFFD";

    /// <summary>The secret, or null when the key ring does not hold the key it was protected with.</summary>
    /// <remarks>
    /// Earlier releases took a payload they could not decrypt as the secret's text, and an edit of such
    /// a provider protected that text under the new key. It is no secret either.
    /// </remarks>
    public string? Read(byte[] stored)
    {
        try
        {
            var secret = Encoding.UTF8.GetString(_protector.Unprotect(stored));
            return secret.StartsWith(PayloadReadAsText, StringComparison.Ordinal) ? null : secret;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// Records on each stored provider whether its client secret can be read
    /// (<see cref="OidcProviderRecord.ClientSecretUnreadable"/>), which the checks of who can sign in
    /// ask in SQL. Runs at every start, so a key ring lost or restored between two is seen. Also protects
    /// a secret that an early release stored as plain text.
    /// </summary>
    /// <remarks>
    /// Providers from configuration sign in with the configured secret, so what their rows hold makes
    /// none of them unreadable.
    /// </remarks>
    public static async Task CheckStoredAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var providers = scope.ServiceProvider.GetRequiredService<IOidcProviderRepository>();
        var configManaged = scope.ServiceProvider.GetRequiredService<IOptions<OidcOptions>>().Value.Providers.Count > 0;
        var secrets = new OidcClientSecrets(scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>());
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger<OidcClientSecrets>();

        var withSecret = (await providers.ListAsync(enabledOnly: false, ct))
            .Where(p => p.ClientSecretEncrypted is not null)
            .ToList();
        if (withSecret.Count == 0)
            return;

        // Unprotect reports a key ring that did not load as a payload it cannot read, which would lock
        // everyone out over a lost connection. Protect throws instead, and leaves the ring loaded.
        secrets.Protect(string.Empty);

        foreach (var provider in withSecret)
        {
            var stored = provider.ClientSecretEncrypted!;
            var secret = TotpSecretProtection.IsProtectedPayload(stored)
                ? stored
                : secrets.Protect(Encoding.UTF8.GetString(stored));
            var unreadable = !configManaged && secrets.Read(secret) is null;
            if (unreadable)
                logger.LogWarning(
                    "The client secret of sign-in provider {ProviderId} cannot be decrypted, so nobody can sign in with it until the secret is entered again",
                    provider.Id);

            if (secret != stored || unreadable != provider.ClientSecretUnreadable)
                await providers.ReplaceSecretAsync(provider.Id, stored, secret, unreadable, ct);
        }
    }
}
