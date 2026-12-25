namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>A reading's row, which an edit of the reading's type can retire by moving the reading to another table.</summary>
public interface IMovedRow
{
    /// <summary>
    /// Whether the row was deleted because its reading moved, so v3 history does not deliver it as a delete
    /// (<c>EntryReadService.LeavesAnotherReading</c>). Never set on a live row: a save that restores one clears it.
    /// </summary>
    bool Moved { get; set; }
}
