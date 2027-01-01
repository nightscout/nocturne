using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.Events;

/// <summary>A committed write, as one change per record type it touched.</summary>
public sealed record RecordsChanged(IReadOnlyList<RecordTypeChange> Changes)
{
    /// <summary>
    /// A write of each of <paramref name="recordTypes"/> that names no record: a store that cannot
    /// materialise what it wrote. <see cref="WriteOrigin.Backfill"/> because the change carries no
    /// record and so is announced to no client.
    /// </summary>
    public static RecordsChanged Written(IEnumerable<Type> recordTypes) =>
        new([.. recordTypes.Select(type => new RecordTypeChange(type, WriteOrigin.Backfill, [], [], []))]);

    /// <summary>A write of one record type.</summary>
    public static RecordsChanged Of<TRecord>(
        WriteOrigin origin,
        IReadOnlyList<TRecord>? created = null,
        IReadOnlyList<TRecord>? updated = null,
        IReadOnlyList<TRecord>? deleted = null) where TRecord : class =>
        new([new RecordTypeChange(typeof(TRecord), origin, created ?? [], updated ?? [], deleted ?? [])]);
}

/// <summary>A record a write moved out of the correlation <paramref name="From"/>, or into its first one.</summary>
/// <param name="RecordType">The record's type.</param>
/// <param name="Id">The record.</param>
/// <param name="From">The correlation id it left.</param>
/// <param name="Timestamp">The time the record is stored at.</param>
public readonly record struct RegroupedRecord(Type RecordType, Guid Id, Guid? From, DateTime Timestamp);

/// <summary>
/// The records of one <paramref name="RecordType"/> a committed write created, updated or deleted.
/// Empty lists mean only that the type was written. The write's records, if it announces any, are in
/// another change.
/// </summary>
/// <remarks>
/// The records are typed by <paramref name="RecordType"/>, not by the list: a V4 record
/// (<see cref="Nocturne.Core.Models.V4.IV4Record"/>) or a document of a legacy collection that has
/// none (food, settings), or that is announced whole (a profile, a device status).
/// </remarks>
public sealed record RecordTypeChange(
    Type RecordType,
    WriteOrigin Origin,
    IReadOnlyList<object> Created,
    IReadOnlyList<object> Updated,
    IReadOnlyList<object> Deleted)
{
    public bool HasRecords => Created.Count + Updated.Count + Deleted.Count > 0;

    /// <summary>
    /// The records the write left as copies that reads hide, whether it wrote them or only replaced them
    /// as the record shown. Those it wrote are in the lists too: a subscriber that keeps what reads show
    /// removes them, and one that reacts to every row does not look here.
    /// </summary>
    public IReadOnlyCollection<Guid> Hidden { get; init; } = [];

    /// <summary>
    /// The records of <see cref="Hidden"/> that the write's linking hid. Reads showed the stored ones until then, also
    /// one the write updated as well; every other record of <see cref="Hidden"/> was a copy before the write.
    /// </summary>
    public IReadOnlyCollection<Guid> Outranked { get; init; } = [];

    /// <summary>
    /// The created records the write linked into a duplicate group that held another record already, whether
    /// reads hide them or show them in its place. Clients may hold that group, also where the writer cannot read it.
    /// A group whose other live records v1 and v3 never serve is one no client holds, so it is not counted, and neither
    /// is one a backfill started while the write was under way, as a backfill tells of a sync's recent records at most.
    /// </summary>
    public IReadOnlyCollection<Guid> Joined { get; init; } = [];

    /// <summary>
    /// The records of <see cref="Deleted"/> that reads already hid as copies. The records that reads show in place of
    /// deleted ones are in <see cref="Updated"/>.
    /// </summary>
    public IReadOnlyCollection<Guid> DeletedCopies { get; init; } = [];

    /// <summary>
    /// The records of <see cref="Updated"/> as they were stored before the write, where the store kept them. One may be
    /// a row the writer's history clamp hides, so a subscriber sends none of them to a client.
    /// </summary>
    public IReadOnlyList<object> Vacated { get; init; } = [];

    /// <summary>
    /// The records of <see cref="Hidden"/> the write only replaced, for a type whose clients hold a record
    /// under another id than its row's (<see cref="Nocturne.Core.Models.StateSpan"/>); empty for every other.
    /// </summary>
    public IReadOnlyList<object> Replaced { get; init; } = [];

    /// <summary>
    /// The updated records a live write changed without being given them: the state spans another one ended or
    /// released. The caller of the write knows of the records it gave, and learns of these only here.
    /// </summary>
    public IReadOnlyCollection<Guid> Settled { get; init; } = [];

    /// <summary>
    /// The state spans a backfill ended or released beside those it was given, as stored: for a backfill they are not in
    /// <see cref="Updated"/>, from which a sync tells clients of its recent records. Nightscout can hold a treatment of one.
    /// </summary>
    public IReadOnlyList<object> SettledUntold { get; init; } = [];

    /// <summary>
    /// The stored records, of any type, the write moved to another correlation id, whether or not it changed anything else
    /// of them. They are in no list for that alone: a subscriber that keeps records served together looks here. What a meal
    /// was before depends on all of them and on <see cref="Vacated"/>, so one change of a write names them all.
    /// </summary>
    public IReadOnlyCollection<RegroupedRecord> Regrouped { get; init; } = [];

    /// <summary>
    /// The stored records that reads show under an id of their own since the write took their duplicate group apart. A
    /// client that holds a group under one id holds none of these, also where one is in <see cref="Updated"/> too.
    /// </summary>
    public IReadOnlyList<object> Separated { get; init; } = [];

    /// <summary>
    /// Whether the created and updated records are stored rows that reads show again, such as a restored one,
    /// rather than rows someone wrote or changed.
    /// </summary>
    public bool Reannounced { get; init; }
}
