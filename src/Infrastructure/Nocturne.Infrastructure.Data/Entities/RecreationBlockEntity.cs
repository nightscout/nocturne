using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A data-free re-creation block: one identity of a record that was erased while its delete still
/// has to stop a re-upload or a connector resync re-creating it. It holds the identity and who wrote
/// the record, never the record's data. Every re-creation check treats it as a user tombstone
/// (<see cref="Extensions.RecreationBlockStore"/>).
/// </summary>
[Table("recreation_blocks")]
public class RecreationBlockEntity : ITenantScoped
{
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>The table the erased record was stored in.</summary>
    [Column("record_table")]
    [MaxLength(64)]
    public string RecordTable { get; set; } = string.Empty;

    /// <summary>Which identity <see cref="Key"/> is, one of <see cref="RecreationBlockKind"/>.</summary>
    [Column("key_kind")]
    [MaxLength(16)]
    public string KeyKind { get; set; } = string.Empty;

    /// <summary>The identity a re-creation check compares, in its <see cref="RecreationBlockKind"/> form.</summary>
    [Column("key")]
    public string Key { get; set; } = string.Empty;

    /// <summary>The erased record's source (a food's <c>external_source</c>), which a re-import release selects on.</summary>
    [Column("data_source")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? DataSource { get; set; }

    /// <summary>The erased record's <c>device</c>, which a re-import release selects on.</summary>
    [Column("device")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? Device { get; set; }

    /// <summary>The credential that wrote the erased record, which a re-import release selects on.</summary>
    [Column("writer_grant_id")]
    public Guid? WriterGrantId { get; set; }

    /// <summary>When the erased record was deleted.</summary>
    [Column("deleted_at")]
    public DateTime DeletedAt { get; set; }
}

/// <summary>The identities a <see cref="RecreationBlockEntity"/> can hold.</summary>
public static class RecreationBlockKind
{
    /// <summary>
    /// The primary key in its lowercase dashed form, which a writer that derives the key from its own
    /// record id (<see cref="Mappers.RecordIdKey.ParseIdToGuid"/>) sends again.
    /// </summary>
    public const string Id = "id";

    public const string LegacyId = "legacy_id";

    public const string OriginalId = "original_id";

    /// <summary><c>data_source|sync_identifier</c>, as <see cref="Extensions.SoftDeleteDedupExtensions.SyncKey(string, string)"/> joins them.</summary>
    public const string SyncKey = "sync_key";

    /// <summary>The correlation id in its lowercase dashed form.</summary>
    public const string CorrelationId = "correlation_id";

    /// <summary><c>external_source|external_id</c>, as a connector names the record it imports.</summary>
    public const string ExternalKey = "external_key";
}
