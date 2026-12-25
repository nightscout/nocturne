using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Nocturne.Core.Constants;

namespace Nocturne.Core.Models;

/// <summary>
/// Time-ranged system state (pump mode, connectivity, override, profile).
/// </summary>
/// <remarks>
/// <para><see cref="StartMills"/> and <see cref="EndMills"/> are computed properties that convert
/// from <see cref="StartTimestamp"/> and <see cref="EndTimestamp"/> to Unix milliseconds for v1/v3 API compatibility.</para>
/// <para><see cref="IsActive"/> returns <c>true</c> when <see cref="EndTimestamp"/> is null,
/// indicating the state is still in effect.</para>
/// </remarks>
/// <seealso cref="StateSpanCategory"/>
/// <seealso cref="Entry"/>
/// <seealso cref="Treatment"/>
public class StateSpan
{
    /// <summary>
    /// Unique identifier (UUID or original source ID)
    /// </summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>The primary key of the stored row, which <see cref="Id"/> is not when the span has an <see cref="OriginalId"/>; null for one not stored.</summary>
    [JsonIgnore]
    public Guid? RecordId { get; set; }

    /// <summary>
    /// The time of the record already stored that a fold opens the span from, which the writer whose upload it folds may
    /// not be able to read; null when the upload holds the record. The span can start at another time, by the pump's clock.
    /// </summary>
    [JsonIgnore]
    public DateTime? OpenedFromRecordAt { get; set; }

    [JsonPropertyName("category")]
    public StateSpanCategory Category { get; set; }

    /// <summary>
    /// State value within the category, cut to what the store holds: an activity's is the type its uploader wrote.
    /// </summary>
    [JsonPropertyName("state")]
    public string? State
    {
        get => _state;
        set => _state = value is null ? null : ColumnText.Fit(value, ColumnLengths.StateSpan.State);
    }

    private string? _state;

    /// <summary>
    /// When this state began as UTC DateTime
    /// </summary>
    [JsonPropertyName("startTimestamp")]
    public DateTime StartTimestamp { get; set; }

    /// <summary>
    /// When this state ended as UTC DateTime (null = active)
    /// </summary>
    [JsonPropertyName("endTimestamp")]
    public DateTime? EndTimestamp { get; set; }

    /// <summary>
    /// When this state began in Unix milliseconds (computed for v1/v3 compatibility)
    /// </summary>
    [JsonPropertyName("startMills")]
    public long StartMills => StartTimestamp.ToMills();

    /// <summary>
    /// When this state ended in Unix milliseconds (computed for v1/v3 compatibility)
    /// </summary>
    [JsonPropertyName("endMills")]
    public long? EndMills => EndTimestamp.HasValue ? EndTimestamp.Value.ToMills() : null;

    /// <summary>
    /// What wrote the span: a data source, or the name of a device, as <see cref="StoredSource"/> keeps it.
    /// </summary>
    [JsonPropertyName("source")]
    public string? Source { get => _source; set => _source = StoredSource(value); }

    private string? _source;

    /// <summary>
    /// <paramref name="source"/> as a span stores it, cut to the length of its column. A device name can be longer, and
    /// its records keep more of it, so a name is compared with a span's source only in this form. Two names that are
    /// equal up to the cut are one source.
    /// </summary>
    [return: NotNullIfNotNull(nameof(source))]
    public static string? StoredSource(string? source) =>
        source is null ? null : ColumnText.Fit(source, ColumnLengths.StateSpan.Source);

    /// <summary>
    /// Category-specific metadata (stored as JSON)
    /// </summary>
    [JsonPropertyName("metadata")]
    public Dictionary<string, object>? Metadata { get; set; }

    /// <inheritdoc cref="StateSpanMetadataExtensions.GivenName"/>
    [JsonPropertyName("givenName")]
    public string? GivenName => Metadata.GivenName();

    /// <summary>
    /// Original ID from source system for deduplication
    /// </summary>
    [JsonPropertyName("originalId")]
    public string? OriginalId { get => _originalId; set => _originalId = LegacyIdCase.Stored(value); }

    private string? _originalId;

    [JsonPropertyName("createdAt")]
    public DateTime? CreatedAt { get; set; }

    [JsonPropertyName("updatedAt")]
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// Returns true if this state span is currently active (no end time)
    /// </summary>
    [JsonIgnore]
    public bool IsActive => !EndTimestamp.HasValue;

    /// <summary>
    /// Whether this is a <see cref="StateSpanCategory.DataExclusion"/> span with no end. No later span ends one, so
    /// statistics leave out every reading from its start on, those still to come included.
    /// </summary>
    public bool LeavesOutEveryLaterReading() => Category == StateSpanCategory.DataExclusion && IsActive;

    /// <summary>
    /// ID of the span that superseded this one.
    /// Set when a new exclusive span (Override, TemporaryTarget, Profile) closes this span.
    /// </summary>
    [JsonPropertyName("supersededById")]
    public string? SupersededById { get; set; }
}
