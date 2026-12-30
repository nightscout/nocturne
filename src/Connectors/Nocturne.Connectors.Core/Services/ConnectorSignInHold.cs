using System.Collections.Frozen;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Keeps a connector whose sign-in its source refused from signing in on its schedule, because each
///     refused password counts towards the vendor's lock of the account that carries the person's data.
/// </summary>
/// <remarks>
///     <para>
///     The hold is stored on the scope tenant's configuration row
///     (<see cref="ConnectorVendorStateKeys.SignInHold"/>), so every instance keeps it. It ends when a
///     person saves any of the connector's settings, also with the same values, when a manual sync starts,
///     and when the values the connector signs in with (<see cref="SignInKeys"/>) are no longer the refused
///     ones. The last covers a setting of the instance, and new values saved while the refused run was
///     going; the same values saved in that moment stay held. With no instance key nothing tells the
///     refused values from others, so only a save or a manual sync ends the hold.
///     </para>
///     <para>
///     Two answers do not prove that the stored password is wrong: a locked account, which the person can
///     have locked themselves, and a refusal of a source that also gives it for a fault
///     (<see cref="ConnectorRegistrationAttribute.RefusalIsUnproven"/>). Those hold for
///     <see cref="Wait"/>, and only a second refusal right after that holds until the person acts.
///     </para>
/// </remarks>
public sealed class ConnectorSignInHold(
    IConnectorConfigurationRepository configurations,
    ISecretEncryptionService encryption,
    TimeProvider timeProvider,
    ILogger<ConnectorSignInHold> logger)
{
    /// <summary>
    ///     A little more than the longest lock a vendor is known to use, the 30 minutes of Eversense.
    /// </summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(35);

    /// <summary>
    ///     The settings a sign-in is made of. Refresh tokens are left out: a connector replaces and clears
    ///     its own, and that must not read as new credentials.
    /// </summary>
    public static readonly FrozenSet<ConnectorPropertyKey> SignInKeys = new[]
    {
        ConnectorPropertyKey.Username,
        ConnectorPropertyKey.Email,
        ConnectorPropertyKey.Password,
        ConnectorPropertyKey.ApiSecret,
        ConnectorPropertyKey.AccessToken,
        ConnectorPropertyKey.Server,
        ConnectorPropertyKey.Region,
        ConnectorPropertyKey.Url,
        ConnectorPropertyKey.ServiceUrl,
    }.ToFrozenSet();

    /// <summary>
    ///     Whether <paramref name="reason"/> says that the source judged the sign-in and refused it, so that
    ///     sending it again only adds to the vendor's count. A source that could not be asked does not, nor
    ///     does one that accepted the credentials and wants the person to act on its own site first. A source
    ///     that asks for a two-factor code does count: each sign-in can send the person another code.
    /// </summary>
    public static bool Refuses(ConnectorSyncReason? reason) => reason
        is ConnectorSyncReason.SignInCredentialsRefused
        or ConnectorSyncReason.SignInSecretRefused
        or ConnectorSyncReason.SignInWrongServer
        or ConnectorSyncReason.SignInAccountLocked
        or ConnectorSyncReason.GlookoTwoFactorRequired;

    /// <summary>
    ///     Whether <paramref name="reason"/> holds a run of <paramref name="config"/>: a refusal, and an answer
    ///     that only a new sign-in helps when the username changed since the stored token was issued. The
    ///     password then belongs to the username before as likely as not, so it is sent once and not on each
    ///     scheduled run.
    /// </summary>
    private static bool Holds(BaseConnectorConfiguration config, ConnectorSyncReason? reason) =>
        Refuses(reason) || (reason is ConnectorSyncReason.SignInReconnectRequired && config.HoldsTokenOfAnotherUsername);

    /// <summary>
    ///     The hold stored for the credentials in <paramref name="config"/>, or null when none is. One whose
    ///     wait is over is returned too, with <see cref="SignInHold.InForce"/> false.
    /// </summary>
    public async Task<SignInHold?> FindAsync(BaseConnectorConfiguration config, CancellationToken ct)
    {
        var json = await configurations.GetVendorStateAsync(NameOf(config), ConnectorVendorStateKeys.SignInHold, ct);
        if (json is null)
            return null;

        StoredHold? stored;
        try
        {
            stored = json.Deserialize<StoredHold>();
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The stored sign-in hold of {ConnectorName} does not read; ignoring it", NameOf(config));
            return null;
        }

        if (stored is null || !Holds(config, stored.Reason) || !IsOf(stored, config))
            return null;

        return new SignInHold(
            stored.Reason,
            stored.Until is not { } until || timeProvider.GetUtcNow() < until,
            AwaitsPerson: stored.Until is null);
    }

    /// <summary>
    ///     Holds the connector when <paramref name="reason"/> is a refusal (<see cref="Holds"/>). A hold
    ///     that cannot be stored is logged: the next run signs in once more, and the refused run still
    ///     reports its refusal.
    /// </summary>
    /// <param name="config">The configuration the refused run signed in with.</param>
    /// <param name="reason">Why the run failed.</param>
    /// <param name="earlier">The hold <see cref="FindAsync"/> gave before the run, whose wait was over.</param>
    /// <returns>Whether <paramref name="reason"/> is a refusal.</returns>
    public async Task<bool> StartIfRefusedAsync(
        BaseConnectorConfiguration config, ConnectorSyncReason? reason, SignInHold? earlier)
    {
        if (reason is not { } refusal || !Holds(config, refusal))
            return false;

        var waits = earlier is null
                    && (refusal == ConnectorSyncReason.SignInAccountLocked
                        || ConnectorRegistrationAttribute.DeclaredOn(config.GetType()).RefusalIsUnproven);
        var hold = new StoredHold(
            refusal,
            encryption.IsConfigured ? encryption.Encrypt(Fingerprint(config)) : null,
            waits ? timeProvider.GetUtcNow() + Wait : null);

        try
        {
            // Not the run's token: a caller who goes away does not take back the refusal.
            var written = await configurations.SetVendorStateAsync(
                NameOf(config), ConnectorVendorStateKeys.SignInHold, JsonSerializer.SerializeToNode(hold)!, CancellationToken.None);
            if (written)
                logger.LogWarning(
                    "{ConnectorName} does not sign in on its schedule {Until}: {Reason}",
                    NameOf(config), waits ? $"for {Wait}" : "until its settings are saved or a person syncs it", refusal);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not hold {ConnectorName} after a refused sign-in", NameOf(config));
        }

        return true;
    }

    /// <summary>Ends the hold, whatever credentials it was for.</summary>
    public Task EndAsync(BaseConnectorConfiguration config, CancellationToken ct) =>
        configurations.RemoveVendorStateAsync(NameOf(config), ConnectorVendorStateKeys.SignInHold, ct);

    private bool IsOf(StoredHold stored, BaseConnectorConfiguration config) =>
        stored.SignIn is null
        || (encryption.TryDecrypt(stored.SignIn, out var fingerprint) && fingerprint == Fingerprint(config));

    private static string NameOf(BaseConnectorConfiguration config) =>
        ConnectorRegistrationAttribute.DeclaredOn(config.GetType()).ConnectorName;

    /// <summary>Whether the two configurations sign in with different values (<see cref="SignInKeys"/>).</summary>
    internal static bool SignInDiffers(BaseConnectorConfiguration one, BaseConnectorConfiguration other) =>
        Fingerprint(one) != Fingerprint(other);

    /// <summary>The values of the <see cref="SignInKeys"/>. Stored encrypted only: a bare hash of a password can be guessed.</summary>
    internal static string Fingerprint(BaseConnectorConfiguration config)
    {
        var values = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var property in config.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            if (property.GetCustomAttribute<ConnectorPropertyAttribute>() is { } setting && SignInKeys.Contains(setting.Key))
                values[setting.GetKeyName()] = property.GetValue(config)?.ToString();

        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    }

    private sealed record StoredHold(
        [property: JsonPropertyName("reason")] ConnectorSyncReason Reason,
        [property: JsonPropertyName("signIn")] string? SignIn,
        [property: JsonPropertyName("until")] DateTimeOffset? Until);
}

/// <summary>A stored hold on a connector's scheduled sign-in; see <see cref="ConnectorSignInHold"/>.</summary>
/// <param name="Reason">Why the source refused the sign-in.</param>
/// <param name="InForce">Whether it still stops a scheduled sign-in.</param>
/// <param name="AwaitsPerson">Whether only a person ends it, not <see cref="ConnectorSignInHold.Wait"/>.</param>
public sealed record SignInHold(ConnectorSyncReason Reason, bool InForce, bool AwaitsPerson);
