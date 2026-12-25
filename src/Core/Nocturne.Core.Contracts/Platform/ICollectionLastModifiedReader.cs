namespace Nocturne.Core.Contracts.Platform;

/// <summary>
/// When the V4 records behind a legacy collection last changed, as the scope's reader sees them.
/// </summary>
public interface ICollectionLastModifiedReader
{
    /// <summary>
    /// The newest <c>SysUpdatedAt</c> across the tables behind <paramref name="collection"/>, deleted
    /// rows included, or null when they hold nothing. For <c>profile</c>, also when the remote-control
    /// registrations the newest document serves last changed, a delete included.
    /// </summary>
    /// <param name="collection">One of <c>entries</c>, <c>treatments</c>, <c>profile</c> and <c>devicestatus</c>.</param>
    /// <param name="ct">Stops the read.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="collection"/> is not one of those.</exception>
    Task<DateTime?> LastModifiedAsync(string collection, CancellationToken ct);

    /// <summary>When what the profile reads serve last changed: for the v1 conditional reads, and for the cursor a v3 search sends.</summary>
    Task<ProfileChange> ProfileChangeAsync(CancellationToken ct);
}

/// <summary>
/// The newest change to any table a profile is read from: its <c>profile</c>
/// <see cref="ICollectionLastModifiedReader.LastModifiedAsync"/>, and the delete of a row since erased, which that
/// stamp forgets with the row.
/// </summary>
/// <param name="At">
/// The time of the change, or null when <paramref name="Unreadable"/> or when no record of one is left: nothing was
/// ever written, or a re-import release removed the last trace of an erased row.
/// </param>
/// <param name="Unreadable">
/// Whether the reader is a public share, which cannot read the erased rows' deletes, so no conditional read of its can
/// be answered 304.
/// </param>
public readonly record struct ProfileChange(DateTime? At, bool Unreadable = false);
