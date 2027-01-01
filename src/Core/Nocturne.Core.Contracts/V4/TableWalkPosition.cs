namespace Nocturne.Core.Contracts.V4;

/// <summary>Where a walk of the caller's tenant's rows, table by table in history order, starts its next window.</summary>
/// <param name="Table">The index of the table the window is in.</param>
/// <param name="At">The <c>sys_updated_at</c> of the row the window starts after.</param>
/// <param name="After">The id of the row the window starts after; empty for a window that starts at a time.</param>
public sealed record TableWalkPosition(int Table, DateTime At, Guid After)
{
    /// <summary>The start of the first table.</summary>
    public static TableWalkPosition Start { get; } = new(0, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), Guid.Empty);
}

/// <param name="Next">Where the next window starts, or null after the last table.</param>
/// <param name="Changed">The rows the window changed.</param>
public sealed record TableWalkStep(TableWalkPosition? Next, int Changed);
