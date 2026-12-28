namespace Nocturne.Core.Models.Connectors;

/// <summary>A tenant's stored configuration of one connector.</summary>
/// <param name="ConnectorName">The canonical (lower-case) connector name.</param>
/// <param name="SecretsJson">The secrets as stored: a JSON object of encrypted values.</param>
/// <param name="EncryptedAddressesJson">
/// The full addresses as stored: a JSON object of encrypted values by configuration key, whose
/// <see cref="ConfigurationJson"/> holds each in its shown form; null when none is held.
/// </param>
/// <param name="LastErrorReason">Why the last sync failed, for the web app to translate; <paramref name="LastErrorMessage"/> is detail for logs.</param>
/// <param name="LastErrorRead">The read that <paramref name="LastErrorReason"/> is about, when it is about one.</param>
/// <param name="VendorStateJson">The connector's vendor state, a JSON object keyed by the connector; null when none is held.</param>
/// <param name="ResumeStateJson">The connector's resume state, a JSON map of named UTC times; null when none is held.</param>
public sealed record ConnectorConfigurationRecord(
    Guid TenantId,
    string ConnectorName,
    string ConfigurationJson,
    string SecretsJson,
    string? EncryptedAddressesJson,
    int SchemaVersion,
    DateTimeOffset LastModified,
    string? ModifiedBy,
    DateTime? LastSyncAttempt,
    DateTime? LastSuccessfulSync,
    string? LastErrorMessage,
    ConnectorSyncReason? LastErrorReason,
    ConnectorFailedRead? LastErrorRead,
    DateTime? LastErrorAt,
    bool IsHealthy,
    string? VendorStateJson,
    string? ResumeStateJson)
{
    /// <summary>
    /// The longest <see cref="LastErrorMessage"/> stored. A connector reports one error per failing
    /// type per chunk, so a long backfill against a persistently failing publisher joins a multi-KB
    /// string; the store cuts it to this length, outside a surrogate pair, and marks the cut, since an
    /// over-length value or a lone surrogate would fail the very write that records the failure.
    /// </summary>
    public const int LastErrorMessageMaxLength = 1000;

    /// <summary>Whether <see cref="SecretsJson"/> holds a saved secret.</summary>
    public bool HoldsSecrets => !string.IsNullOrEmpty(SecretsJson) && SecretsJson != "{}";

    /// <summary>
    /// Leaves <see cref="SecretsJson"/>, <see cref="EncryptedAddressesJson"/> and the configuration out of
    /// the generated text form, so a logged record never carries them.
    /// </summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"TenantId = {TenantId}, ConnectorName = {ConnectorName}, SchemaVersion = {SchemaVersion}, ");
        builder.Append($"LastModified = {LastModified}, IsHealthy = {IsHealthy}, LastSuccessfulSync = {LastSuccessfulSync}");
        return true;
    }
}

/// <summary>
/// The health fields a sync run reports. A null field is left as stored; a <c>Clear</c> flag empties
/// its field and outranks the value beside it.
/// </summary>
/// <param name="LastErrorRead">
/// The read <paramref name="LastErrorReason"/> is about. It is written and cleared with the reason, so a null
/// beside a reason empties it.
/// </param>
public sealed record ConnectorHealthUpdate(
    DateTime? LastSyncAttempt = null,
    DateTime? LastSuccessfulSync = null,
    string? LastErrorMessage = null,
    bool ClearLastErrorMessage = false,
    ConnectorSyncReason? LastErrorReason = null,
    ConnectorFailedRead? LastErrorRead = null,
    bool ClearLastErrorReason = false,
    DateTime? LastErrorAt = null,
    bool ClearLastErrorAt = false,
    bool? IsHealthy = null);

/// <summary>
/// The stored record of a job that runs a tenant's connectors one after another: a platform admin's cursor
/// reset, or a re-import after a change to the time zone history, which has a <paramref name="RecorrectionJson"/>.
/// </summary>
/// <param name="State">The job state by name, as the startup sweep matches it.</param>
/// <param name="ConnectorsJson">The per-connector progress snapshot, serialized.</param>
/// <param name="RequestJson">
/// The lower bound and data types a reset was asked for, serialized, and nothing else; null on a re-import, and
/// on a reset an older version stored, which cannot be run again.
/// </param>
/// <param name="Revision">How many times the record has been written since it was stored.</param>
/// <param name="Interruptions">The runs in a row that were cut off part way through a connector and could not store it.</param>
/// <param name="RecorrectionJson">Where the re-import of each connector starts, serialized; null on a reset.</param>
public sealed record ConnectorResetJobRecord(
    Guid Id,
    Guid TenantId,
    string TenantSlug,
    string State,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    string? ErrorMessage,
    int TotalConnectors,
    int CompletedConnectors,
    string? ConnectorsJson,
    string? RequestJson = null,
    int Revision = 0,
    int Interruptions = 0,
    string? RecorrectionJson = null);
