using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data;

/// <summary>
/// Which soft-deletable entities outside the <see cref="V3CollectionTables"/> hold patient records. The
/// retention purge erases a deleted row of one only when a person asked for the delete: its
/// <c>deleted_by_user</c> is set, or its <see cref="NocturneDbContext.ReleasedDeleteAtProperty"/> is
/// its <c>deleted_at</c>.
/// </summary>
/// <remarks>
/// Allowing a re-import clears <c>deleted_by_user</c>, which blocks one, so the released delete is kept as
/// its time rather than as a flag: once the row is live again and a sync deletes it, the two times differ and
/// the row stays, whichever path or version of Nocturne wrote it.
/// </remarks>
public static class PatientRecordRetention
{
    private static readonly IReadOnlySet<Type> NotPatientRecords =
        new HashSet<Type> { typeof(GoalEntity), typeof(ReportSpecEntity) };

    private static readonly IReadOnlySet<Type> NeverPurged =
        V3CollectionTables.Collections.Values.SelectMany(collection => collection.Entities).ToHashSet();

    /// <summary>
    /// Whether <paramref name="entity"/> is such an entity. A new tenant-scoped soft-deletable entity is one
    /// until it is named as holding no patient record.
    /// </summary>
    public static bool Covers(Type entity) =>
        typeof(ISoftDeletable).IsAssignableFrom(entity)
        && typeof(ITenantScoped).IsAssignableFrom(entity)
        && !NeverPurged.Contains(entity)
        && !NotPatientRecords.Contains(entity);
}
