using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// PostgreSQL entity for storing connector configuration.
/// Runtime-configurable properties are stored as JSON in ConfigurationJson.
/// Secret properties (passwords, API keys) are stored encrypted in SecretsJson.
/// </summary>
[Table("connector_configurations")]
public class ConnectorConfigurationEntity : ITenantScoped, ISystemTimestamped
{
    public const int ModifiedByLength = 200;

    /// <summary>
    /// Identifier of the tenant this connector configuration belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Primary key - UUID Version 7 for time-ordered, globally unique identification
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// The connector name (e.g., "dexcom", "glooko", "librelinkup").
    /// </summary>
    /// <remarks>
    /// Stored canonical whatever spelling the writer had, because the unique index over
    /// (connector_name, tenant_id) is case-sensitive: two spellings of one connector are two rows
    /// for the same tenant, and every later read picks one of them arbitrarily.
    /// </remarks>
    [Column("connector_name")]
    [Required]
    [MaxLength(100)]
    public string ConnectorName
    {
        get => _connectorName;
        set => _connectorName = ConnectorNames.Canonical(value);
    }

    private string _connectorName = string.Empty;

    /// <summary>
    /// Runtime configuration as JSON (non-secret properties marked with [RuntimeConfigurable])
    /// </summary>
    [Column("configuration", TypeName = "jsonb")]
    public string ConfigurationJson { get; set; } = "{}";

    /// <summary>
    /// Encrypted secrets as JSON (properties marked with [Secret], encrypted with AES-256-GCM)
    /// Each secret value is stored as: base64(nonce || ciphertext || tag)
    /// </summary>
    [Column("secrets", TypeName = "jsonb")]
    public string SecretsJson { get; set; } = "{}";

    /// <summary>
    /// The full addresses of the configuration (each property its schema marks <c>x-address</c>) as a
    /// JSON object of encrypted values by configuration key, encrypted as <see cref="SecretsJson"/> is.
    /// <see cref="ConfigurationJson"/> holds each in its shown form. Kept apart from
    /// <see cref="SecretsJson"/>, which says whether the connector holds a secret. Null when none is held.
    /// </summary>
    [Column("encrypted_addresses", TypeName = "jsonb")]
    public string? EncryptedAddressesJson { get; set; }

    /// <summary>
    /// Schema version for migration support when configuration structure changes
    /// </summary>
    [Column("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    /// <summary>
    /// When the configuration was last modified.
    /// NocturneDbContext stamps this on insert, unconditionally: a value assigned before the insert
    /// does not survive it. An update keeps whatever the caller assigns.
    /// </summary>
    [Column("last_modified")]
    public DateTimeOffset LastModified { get; set; }

    /// <summary>
    /// Who last modified the configuration (user email, "system", etc.)
    /// </summary>
    [Column("modified_by")]
    [MaxLength(ModifiedByLength)]
    public string? ModifiedBy { get; set; }

    /// <summary>
    /// System-generated creation timestamp for audit tracking
    /// </summary>
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    /// <summary>
    /// System-generated update timestamp for audit tracking
    /// </summary>
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }

    /// <summary>
    /// When the connector last attempted to sync
    /// </summary>
    [Column("last_sync_attempt")]
    public DateTime? LastSyncAttempt { get; set; }

    /// <summary>
    /// When the connector last successfully completed a sync
    /// </summary>
    [Column("last_successful_sync")]
    public DateTime? LastSuccessfulSync { get; set; }

    /// <summary>Maximum stored length of <see cref="LastErrorMessage"/>; see <see cref="ConnectorConfigurationRecord.LastErrorMessageMaxLength"/>.</summary>
    public const int LastErrorMessageMaxLength = ConnectorConfigurationRecord.LastErrorMessageMaxLength;

    /// <summary>
    /// The error message from the most recent failure
    /// </summary>
    [Column("last_error_message")]
    [MaxLength(LastErrorMessageMaxLength)]
    public string? LastErrorMessage { get; set; }

    /// <summary>Why the most recent sync failed, stored as the wire name of the reason.</summary>
    [Column("last_error_reason")]
    public ConnectorSyncReason? LastErrorReason { get; set; }

    /// <summary>What was read when the most recent sync failed, stored as the wire name of the read.</summary>
    [Column("last_error_read")]
    public ConnectorRead? LastErrorRead { get; set; }

    /// <summary>The status number the source answered <see cref="LastErrorRead"/> with, if it answered.</summary>
    [Column("last_error_read_status")]
    public int? LastErrorReadStatus { get; set; }

    /// <summary>
    /// When the error occurred
    /// </summary>
    [Column("last_error_at")]
    public DateTime? LastErrorAt { get; set; }

    /// <summary>
    /// Current health status
    /// </summary>
    [Column("is_healthy")]
    public bool IsHealthy { get; set; } = true;

    /// <summary>
    /// The connector's vendor state (<c>ConnectorStateSlots.Vendor</c>): a JSON object of values the
    /// connector names and the base does not interpret, such as a vendor's scan cursors. The column
    /// keeps its earlier name so an older image still reads the table.
    /// </summary>
    [Column("sync_cursors", TypeName = "jsonb")]
    public string? VendorStateJson { get; set; }

    /// <summary>
    /// The connector's resume state (<c>ConnectorStateSlots.Resume</c>): a JSON map of named UTC times,
    /// the connector's schedule stamps and the base's crawl marks. Runtime sync state like
    /// <see cref="LastSuccessfulSync"/>, never part of the user-editable configuration. The column
    /// keeps its earlier name so an older image still reads the table.
    /// </summary>
    [Column("backfill_low_water_marks", TypeName = "jsonb")]
    public string? ResumeStateJson { get; set; }
}
