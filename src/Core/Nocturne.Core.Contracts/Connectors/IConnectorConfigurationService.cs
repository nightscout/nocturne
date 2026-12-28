using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>What a secrets save did with a Nightscout API secret it carried.</summary>
public class ConnectorSecretsSaveResult
{
    /// <summary>
    /// Whether a live credential already held the API secret, so the save adopted nothing and that
    /// credential still governs.
    /// </summary>
    public bool SecretAlreadyInUse { get; set; }

    /// <summary>When the credential that already holds the secret stops; null when it does not.</summary>
    public DateTime? SecretInUseStopsAt { get; set; }

    /// <summary>
    /// Whether the save carried an API secret that the caller may not make into a credential
    /// (<see cref="ConnectorSecretSaver.MayAdopt"/>), or that the caller lost the access the request read
    /// before it was made into one (<see cref="MemberAccessChangedException"/>), so the connector keeps it
    /// for its own use only and no credential was made, changed or stopped.
    /// </summary>
    public bool NotAdopted { get; set; }
}

/// <summary>
/// The caller saving a connector's secrets, as far as adopting a Nightscout API secret goes: the
/// maker of the credential it would become, and what the caller may give on the site.
/// </summary>
/// <param name="Maker">
/// The member the adopted credential is stamped with; null when the credential the caller presented lost
/// its access before the save (<see cref="MemberAccessChangedException"/>), so the caller may not adopt.
/// </param>
/// <param name="GrantedScopes">The scopes the caller may give: those of its direct reason, not a team's.</param>
/// <param name="HistoryClamped">Whether what the caller gives must read only the last 24 hours.</param>
public sealed record ConnectorSecretSaver(CredentialMaker? Maker, IReadOnlySet<string> GrantedScopes, bool HistoryClamped)
{
    /// <summary>
    /// Whether the caller may make the secret into a credential. The credential carries
    /// <see cref="Scope.HealthReadWrite"/> with no history limit, so only a caller with a maker who may
    /// change the site's settings, and so may make credentials anyway, and whose own reads are not
    /// limited, makes one: nothing a caller makes is wider than the caller.
    /// </summary>
    public bool MayAdopt => Maker is not null && MayAdoptFor(GrantedScopes, HistoryClamped);

    /// <summary>The rule <see cref="MayAdopt"/> applies, for a caller with no maker yet.</summary>
    public static bool MayAdoptFor(IReadOnlySet<string> grantedScopes, bool historyClamped) =>
        Scope.Satisfies(grantedScopes, Scope.TenantSettings) && !historyClamped;
}

/// <summary>
/// Response model for connector configuration retrieval.
/// Contains both runtime configuration (from DB) and schema information.
/// Secrets are never included in responses.
/// </summary>
public class ConnectorConfigurationResponse
{
    /// <summary>
    /// The connector name (e.g., "Dexcom", "Glooko", "LibreLinkUp").
    /// </summary>
    public string ConnectorName { get; set; } = string.Empty;

    /// <summary>
    /// Runtime configuration values as JSON.
    /// Only includes properties marked with [RuntimeConfigurable].
    /// Secrets are excluded.
    /// </summary>
    public JsonDocument Configuration { get; set; } = JsonDocument.Parse("{}");

    /// <summary>
    /// Schema version for migration support.
    /// </summary>
    public int SchemaVersion { get; set; } = 1;

    public bool IsActive { get; set; } = true;

    public DateTimeOffset LastModified { get; set; }

    /// <summary>
    /// Who last modified the configuration.
    /// </summary>
    public string? ModifiedBy { get; set; }

    public DateTime? LastSyncAttempt { get; set; }

    /// <summary>
    /// When the connector last successfully completed a sync.
    /// </summary>
    public DateTime? LastSuccessfulSync { get; set; }

    /// <summary>
    /// The error message from the most recent failure.
    /// </summary>
    public string? LastErrorMessage { get; set; }

    /// <summary>Why the most recent sync failed, which the web app words.</summary>
    public ConnectorSyncReason? LastErrorReason { get; set; }

    /// <summary>The read that <see cref="LastErrorReason"/> is about, when it is about one.</summary>
    public ConnectorFailedRead? LastErrorRead { get; set; }

    public DateTime? LastErrorAt { get; set; }

    public bool IsHealthy { get; set; } = true;

    /// <summary>
    /// The configuration keys the caller may not change: a destination while the connector holds a
    /// secret or sends records, and a records-sending option that is off. Empty for a caller who may
    /// change the site's settings at their own sign-in.
    /// </summary>
    public IReadOnlyList<string> LockedKeys { get; set; } = [];

    /// <summary>
    /// The address keys whose ciphertext is missing or does not decrypt. Plain origins remain readable
    /// without an encryption key. Each unreadable address reads blank in <see cref="Configuration"/>.
    /// </summary>
    public IReadOnlyList<string> UnreadableAddresses { get; set; } = [];

    /// <summary>
    /// The origins of <see cref="Configuration"/> that are on a private network and that a platform administrator
    /// approved with a save, so the connector may reach them on a server with several sites.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<string> ApprovedOrigins { get; set; } = [];
}

public class ConnectorStatusInfo
{
    public string ConnectorName { get; set; } = string.Empty;

    /// <summary>
    /// The <c>enabled</c> flag in the stored <c>ConfigurationJson</c>, which
    /// <see cref="IConnectorConfigurationService.SetActiveAsync"/> writes; true when the key is
    /// absent, false when there is no stored configuration.
    /// </summary>
    public bool IsEnabled { get; set; }

    public bool HasDatabaseConfig { get; set; }

    public bool HasSecrets { get; set; }

    /// <summary>The names of the secrets that hold a stored value; never the values.</summary>
    public IReadOnlyList<string> StoredSecrets { get; set; } = [];

    public DateTimeOffset? LastModified { get; set; }
}

/// <summary>
/// Service for managing connector configurations stored in the database. Secrets and full
/// addresses are stored encrypted, apart from the runtime configuration.
/// </summary>
public interface IConnectorConfigurationService
{
    /// <summary>
    /// The runtime configuration stored in the database, never including secrets; connectors read
    /// those through <see cref="GetSecretsAsync"/>. Each address (a property whose schema marks it
    /// <c>x-address</c>) is in full, decrypted from where a save stored it, so a reader that shows the
    /// configuration shows each in its shown form. Unreadable addresses are blank and named in
    /// <see cref="ConnectorConfigurationResponse.UnreadableAddresses"/>.
    /// </summary>
    /// <param name="connectorName">The connector name (e.g., "Dexcom")</param>
    /// <param name="ct">Cancels the operation</param>
    /// <returns>Configuration response or null if not found</returns>
    Task<ConnectorConfigurationResponse?> GetConfigurationAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// The stored row read and decrypted once, with what a check on it needs beside the response
    /// (<see cref="StoredConnectorConfiguration"/>). A request that makes several checks reads it here
    /// and hands it to each. Null when the connector has no stored configuration.
    /// </summary>
    Task<StoredConnectorConfiguration?> GetStoredAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// Saves or updates runtime configuration for a connector.
    /// Only properties marked with [RuntimeConfigurable] are stored. A stored row keeps its enabled
    /// flag whatever the document carries, and a row with none takes the document's
    /// (<see cref="ConnectorEnabledKey"/>); <see cref="SetActiveAsync"/> is the way to change it.
    /// Each address is stored encrypted, and the configuration holds only its shown form. An address
    /// left out or blank is not kept from the stored one: the document is the whole configuration,
    /// and only a <paramref name="carried"/> ciphertext is stored again.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="configuration">Runtime configuration values as JSON</param>
    /// <param name="modifiedBy">Who is making the change</param>
    /// <param name="carried">
    /// Unreadable addresses (<see cref="StoredConnectorConfiguration.Unreadable"/>) whose ciphertext is stored
    /// again as it is, for an optional address the save leaves out. An address the document names
    /// replaces its carried ciphertext.
    /// </param>
    /// <param name="approvedOrigins">
    /// The origins the caller says the connector may reach on a private network. Those of the document are approved
    /// when a platform administrator saves; from anyone else they count for nothing. An origin that was
    /// approved before and is still in the document stays approved.
    /// </param>
    /// <param name="ct">Cancels the operation</param>
    /// <returns>The row the save wrote, as <see cref="GetStoredAsync"/> gives it</returns>
    /// <exception cref="SecretEncryptionNotConfiguredException">
    /// Encryption is not configured and an address holds a path, query, fragment or user info.
    /// </exception>
    Task<StoredConnectorConfiguration> SaveConfigurationAsync(
        string connectorName,
        JsonDocument configuration,
        string? modifiedBy = null,
        IReadOnlyCollection<UnreadableAddress>? carried = null,
        IReadOnlyCollection<string>? approvedOrigins = null,
        CancellationToken ct = default);

    /// <summary>
    /// <see cref="SaveConfigurationAsync"/> for a change judged against <paramref name="read"/>, what
    /// <see cref="GetStoredAsync"/> gave; null, with nothing saved, when the row has been written or deleted since,
    /// or was made since when <paramref name="read"/> is null.
    /// </summary>
    Task<StoredConnectorConfiguration?> SaveConfigurationUnchangedAsync(
        string connectorName,
        JsonDocument configuration,
        StoredConnectorConfiguration? read,
        string? modifiedBy,
        IReadOnlyCollection<UnreadableAddress>? carried,
        IReadOnlyCollection<string>? approvedOrigins,
        CancellationToken ct);

    /// <summary>
    /// The origins of <paramref name="configuration"/>, with its addresses in full, that a save by this caller has to
    /// approve: those on a private network that are not approved in <paramref name="stored"/>. None for a caller who
    /// is no platform administrator, whose save approves nothing, and none on a server with one site, where a
    /// connector may reach them without an approval.
    /// </summary>
    Task<IReadOnlyList<string>> GetOriginsToApproveAsync(
        string connectorName, JsonDocument configuration, StoredConnectorConfiguration? stored, CancellationToken ct);

    /// <summary>
    /// Saves a configuration and the secrets that belong to it in one write, for a sign-in whose tokens
    /// work only with the account and region the configuration names. Each is stored as
    /// <see cref="SaveConfigurationAsync"/> and <see cref="SaveSecretsAsync"/> store it, but no secret is
    /// adopted as a credential.
    /// </summary>
    /// <exception cref="SecretEncryptionNotConfiguredException">Thrown when secret encryption is not configured.</exception>
    Task SaveConfigurationWithSecretsAsync(
        string connectorName,
        JsonDocument configuration,
        Dictionary<string, string> secrets,
        string? modifiedBy,
        CancellationToken ct = default);

    /// <summary>
    /// The top-level keys a connector's configuration type binds, secrets and sync toggles
    /// included, each with its property type, or null when the connector or its type is unknown.
    /// The enabled flag is in the map only as <c>enabled</c>; <see cref="ConnectorEnabledKey"/>
    /// matches its other casings.
    /// </summary>
    Task<IReadOnlyDictionary<string, Type>?> GetBoundKeysAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// Saves encrypted secrets for a connector.
    /// Secrets are encrypted using AES-256-GCM before storage.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="secrets">Dictionary of secret property names to plaintext values</param>
    /// <param name="modifiedBy">Who is making the change</param>
    /// <param name="saver">
    /// The caller saving a Nightscout API secret. When they may (<see cref="ConnectorSecretSaver.MayAdopt"/>),
    /// the secret is adopted as a device credential that stops when their access ends. With no saver
    /// no secret is adopted.
    /// </param>
    /// <param name="ct">Cancels the operation</param>
    /// <returns>What the save did with a Nightscout API secret it carried.</returns>
    /// <exception cref="SecretEncryptionNotConfiguredException">Thrown when secret encryption is not configured.</exception>
    Task<ConnectorSecretsSaveResult> SaveSecretsAsync(
        string connectorName,
        Dictionary<string, string> secrets,
        string? modifiedBy,
        ConnectorSecretSaver? saver,
        CancellationToken ct = default);

    /// <summary>
    /// Saves the secrets a connector rotates or derives during its own run, attributed to
    /// <see cref="RuntimeModifiedBy"/>. Stores them as <see cref="SaveSecretsAsync"/> does, but empties
    /// no cache, nudges no poller, broadcasts no change and adopts no legacy grant: the writer already
    /// holds the values. An emptied token cache would make the next sync refresh again, and a nudge
    /// would run that sync a minute later.
    /// <para>
    /// A run writes only over the secrets it read. When the stored ones have changed since, someone saved
    /// or deleted them while the run was going, or another run was first, and that write stays. A connector
    /// whose configuration was deleted during the run stays deleted.
    /// </para>
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="readSecrets">The secrets the run read, or those of its own last write</param>
    /// <param name="secrets">The whole secrets document to store</param>
    /// <param name="ct">Cancels the operation</param>
    /// <returns>
    /// Whether the connector now holds <paramref name="secrets"/>; false when it holds others, or no longer
    /// has a configuration, and nothing was written.
    /// </returns>
    /// <exception cref="SecretEncryptionNotConfiguredException">Thrown when secret encryption is not configured.</exception>
    Task<bool> SaveRuntimeSecretsAsync(
        string connectorName,
        IReadOnlyDictionary<string, string> readSecrets,
        Dictionary<string, string> secrets,
        CancellationToken ct = default);

    /// <summary>The <c>modifiedBy</c> of a write a connector makes during its own run.</summary>
    const string RuntimeModifiedBy = "connector-runtime";

    /// <summary>Decrypted secrets, for connectors' internal use only.</summary>
    /// <returns>Dictionary of secret property names to plaintext values</returns>
    Task<Dictionary<string, string>> GetSecretsAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// JSON Schema generated from the attributes on the connector's configuration class.
    /// </summary>
    /// <returns>JSON Schema document</returns>
    Task<JsonDocument> GetSchemaAsync(string connectorName, CancellationToken ct = default);

    Task<IReadOnlyList<ConnectorStatusInfo>> GetAllConnectorStatusAsync(CancellationToken ct = default);

    /// <summary>
    /// Enables or disables a connector configuration.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="isActive">Whether the connector should be active</param>
    /// <param name="modifiedBy">Who is making the change</param>
    /// <param name="ct">Cancels the operation</param>
    Task SetActiveAsync(string connectorName, bool isActive, string? modifiedBy = null, CancellationToken ct = default);

    /// <returns>True if configuration was deleted, false if it didn't exist</returns>
    Task<bool> DeleteConfigurationAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// Whether the tenant's connectors start without the server's own settings (<c>CONNECT_{PREFIX}_*</c>), which hold
    /// one account: they are for the only site of a server, and with several sites each enters its own. The switch
    /// that turns a connector off for the server holds for every site.
    /// </summary>
    Task<bool> LeavesOutInstanceSettingsAsync(CancellationToken ct = default);

    /// <summary>
    /// Lets the connector store the data of the person its account lists in place of the one whose data the site
    /// holds (<see cref="FollowedPerson"/>).
    /// </summary>
    /// <returns><c>false</c> when the connector does not wait for an answer about <paramref name="personId"/>.</returns>
    Task<bool> AcceptOtherPersonAsync(string connectorName, string personId, CancellationToken ct = default);

    /// <summary>
    /// The values a running connector actually uses, including those resolved from environment
    /// variables. Secrets are left out, and an address is in its shown form only.
    /// </summary>
    /// <returns>Dictionary of property names to effective values, or null if connector is not reachable</returns>
    Task<Dictionary<string, object?>?> GetEffectiveConfigurationAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// How far back the connector's source serves records under the tenant's stored configuration,
    /// bound over the instance's settings as a run binds it. Null when the tenant stores none or the
    /// connector is unknown.
    /// </summary>
    Task<ConnectorHistoryReach?> GetHistoryReachAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// Whether the connector has asked its source for profiles and none ever came
    /// (<see cref="ConnectorVendorStateKeys.ProfileCame"/>). False while its profiles are turned off.
    /// </summary>
    Task<bool> NoProfileCameAsync(string connectorName, CancellationToken ct = default);

    /// <summary>
    /// The tenant's enabled connectors that read local clock time through its time zone history under
    /// their stored configuration, each bound over the instance's settings as a run binds it. One with none
    /// of its supported data types turned on reads nothing, so it is left out. Reads no secret or address. A
    /// stored document that is not a JSON object reads as disabled.
    /// </summary>
    /// <param name="now">Now, which each connector's re-correction start is counted back from.</param>
    /// <param name="ct">Cancels the operation</param>
    Task<IReadOnlyList<ConnectorTimelineReader>> GetTimelineReadersAsync(DateTime now, CancellationToken ct = default);

    /// <returns>The health state, or null if the connector is not found</returns>
    Task<ConnectorHealthStateDto?> GetHealthStateAsync(
        string connectorName,
        CancellationToken ct = default
    );

    /// <param name="connectorName">The connector name</param>
    /// <param name="lastSyncAttempt">When the connector last attempted to sync</param>
    /// <param name="lastSuccessfulSync">When the connector last successfully completed a sync</param>
    /// <param name="lastErrorMessage">The detail of the most recent failure, for logs</param>
    /// <param name="lastErrorReason">Why the most recent failure happened; cleared with an empty <paramref name="lastErrorMessage"/>, and both are cleared by a healthy write that passes neither</param>
    /// <param name="lastErrorRead">The read <paramref name="lastErrorReason"/> is about; stored and cleared with it</param>
    /// <param name="lastErrorAt">When the error occurred</param>
    /// <param name="isHealthy">Current health status</param>
    /// <param name="ct">Cancels the operation</param>
    Task UpdateHealthStateAsync(
        string connectorName,
        DateTime? lastSyncAttempt = null,
        DateTime? lastSuccessfulSync = null,
        string? lastErrorMessage = null,
        ConnectorSyncReason? lastErrorReason = null,
        ConnectorFailedRead? lastErrorRead = null,
        DateTime? lastErrorAt = null,
        bool? isHealthy = null,
        CancellationToken ct = default
    );
}

public class SetActiveRequest
{
    /// <summary>
    /// Whether the connector should be active.
    /// </summary>
    public bool IsActive { get; set; }
}

/// <summary>
/// Request model for verifying connector credentials. Carries the same field shapes the
/// configuration and secrets PUT endpoints accept; the values are used for a single live
/// authentication attempt and are never persisted.
/// </summary>
public class VerifyConnectorCredentialsRequest
{
    /// <summary>
    /// The non-secret configuration values, keyed by camelCase property name.
    /// </summary>
    public JsonDocument? Configuration { get; set; }

    /// <summary>
    /// The secret values (passwords, tokens), keyed by camelCase property name.
    /// </summary>
    public Dictionary<string, string>? Secrets { get; set; }

    /// <summary>
    /// The camelCase secret keys to verify from the tenant's stored secrets, so a masked secret
    /// need not be typed again. Verifies the stored configuration; a submitted configuration must
    /// match it.
    /// </summary>
    public List<string>? StoredSecrets { get; set; }
}
