namespace Nocturne.Core.Models.V4;

/// <summary>
/// A record of which a connector's row keeps the fields a person changed: what the source sends for one of
/// <see cref="EditedFields"/> no longer reaches the row.
/// </summary>
public interface IPersonEditable
{
    /// <summary>
    /// The names of the fields a person changed, or null when there are none. Never on the wire, and written
    /// only when the record is inserted: an update leaves the stored names to the repository.
    /// </summary>
    string[]? EditedFields { get; set; }

    /// <summary>Whether a person changed <paramref name="field"/>.</summary>
    bool HoldsEdit(string field) => EditedFields?.Contains(field) == true;
}

/// <summary>
/// Marks a record, and the row it is stored in, whose type began to mark edits when a person's edits were already read
/// from the audit log. The marks do not name every edit of a row: one from before is only in the log, or nowhere once the
/// log let go of it. So a copy of another site's record that a person edited is neither corrected nor deleted, marked or
/// not, and takes no later value of its source.
/// </summary>
public interface IPartlyMarkedEdits;
