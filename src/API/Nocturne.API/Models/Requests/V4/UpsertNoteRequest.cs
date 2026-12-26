namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// Request body for upserting a user note or announcement via the V4 API.
/// </summary>
/// <seealso cref="Validators.V4.UpsertNoteRequestValidator"/>
/// <seealso cref="Nocturne.API.Controllers.V4.Treatments.NoteController"/>
public class UpsertNoteRequest : IBulkUpsertRequest, IRepeatableCreateRequest
{
    /// <summary>
    /// Optional id for the new record, chosen by the sender, so that a create whose answer was lost can be sent again.
    /// Not accepted with a sync identifier or in a bulk create.
    /// </summary>
    public Guid? RecordId { get; set; }

    /// <summary>
    /// Set when a create with this <see cref="RecordId"/> was sent before: the stored record takes the values of this
    /// request. Without it, a record that is already stored stays as it is.
    /// </summary>
    public bool IsRepeat { get; set; }

    /// <summary>
    /// When the note was created.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes at the time of the event, for local-time display.
    /// </summary>
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Identifier of the device that created the note.
    /// </summary>
    public string? Device { get; set; }

    /// <summary>
    /// Name of the application that submitted this record.
    /// </summary>
    public string? App { get; set; }

    /// <summary>
    /// Upstream data source identifier.
    /// </summary>
    public string? DataSource { get; set; }

    /// <summary>
    /// Note body text (capped at 10,000 characters).
    /// </summary>
    public string? Text { get; set; }

    /// <summary>
    /// Nightscout-compatible event type string (capped at 200 characters).
    /// </summary>
    public string? EventType { get; set; }

    /// <summary>
    /// When true, the note is displayed as a prominent announcement.
    /// </summary>
    public bool IsAnnouncement { get; set; }

    /// <summary>
    /// Upstream sync identifier for deduplication.
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Correlation identifier of the group that the note belongs to, such as the `correlationId` of a bolus. An update
    /// without it leaves the note in its group.
    /// </summary>
    public Guid? CorrelationId { get; set; }
}
