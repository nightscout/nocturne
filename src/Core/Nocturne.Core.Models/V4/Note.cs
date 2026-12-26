using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// User note or annotation record, capturing free-text observations and announcements.
/// </summary>
/// <remarks>
/// This is the V4 equivalent of a legacy <see cref="Treatment"/> with an event type that
/// carries text content (e.g., "Note", "Announcement", "Question"). The
/// <see cref="EventType"/> field preserves the original legacy event type string.
/// </remarks>
/// <seealso cref="Treatment"/>
/// <seealso cref="IV4Record"/>
/// <seealso cref="DeviceEvent"/>
[JsonSchemaFlatten]
public class Note : V4RecordBase, ISyncIdentified, IPersonEditable, IPartlyMarkedEdits
{
    /// <inheritdoc />
    [JsonIgnore]
    public string[]? EditedFields { get; set; }

    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Original event type (user-specified freeform)
    /// </summary>
    public string? EventType { get; set; }

    public bool IsAnnouncement { get; set; }

    /// <summary>
    /// APS system sync/deduplication identifier (used by Loop and AAPS)
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// The member who wrote the note in Nocturne. Null for a note from an app or a connector, and for one older than
    /// this field. A write cannot set it.
    /// </summary>
    [JsonIgnore]
    public Guid? CreatedBySubjectId { get; set; }

    /// <summary>
    /// The name of who wrote the note: the member, or for a note from an app the name that the app sent. Filled when a
    /// note is read, and null when neither is known or the reader may not know the member. The answer to a create and a
    /// live event do not have it.
    /// </summary>
    public string? Author { get; set; }
}
