using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>A write that linked records as copies, or wrote over some.</summary>
/// <param name="Linked">The rows it hid, whether it wrote them or only replaced them as the row shown, and those it inserted into a stored group.</param>
/// <param name="Inserted">The rows it inserted.</param>
/// <param name="Updated">The stored rows it wrote over.</param>
/// <param name="Unshown">
/// The rows that name a treatment it wrote and that reads did not show it as. The write reports a row as hidden only
/// when it changed that row, so one of these may be a copy it left as it was.
/// </param>
internal sealed record CopyWrite(
    LinkedCopies Linked, IReadOnlySet<Guid> Inserted, IReadOnlySet<Guid> Updated, ILookup<Type, Guid> Unshown);

/// <summary>The live duplicate group a stored record is in.</summary>
/// <param name="PrimaryId">The row reads show the group as.</param>
/// <param name="IdentityId">The row whose id reads serve the group under.</param>
/// <param name="Copies">The ids of the group and of its rows.</param>
internal sealed record ServedGroup(Guid PrimaryId, Guid IdentityId, TreatmentCopies Copies)
{
    /// <summary>
    /// The other row a by-id read, update or delete naming <paramref name="row"/> reaches: the primary when it names the
    /// identity, else none.
    /// </summary>
    public Guid? ReachedFrom(Guid row) => row == IdentityId && row != PrimaryId ? PrimaryId : null;
}

/// <summary>A stored row and the model it holds.</summary>
internal readonly record struct StoredTreatmentRow(Type Model, Guid Id);

/// <summary>
/// The <paramref name="Treatments"/> reads serve from <paramref name="Around"/>, the rows a write of
/// <paramref name="Written"/> can change the serving of.
/// </summary>
internal sealed record ServedRows(
    IReadOnlyCollection<StoredTreatmentRow> Written, IReadOnlyCollection<StoredTreatmentRow> Around, IReadOnlyList<Treatment> Treatments);

/// <summary>A treatment as reads serve it after a write, and whether a client that held what reads served before holds none under its id.</summary>
internal sealed record ServedChange(Treatment Served, bool Created)
{
    /// <summary>
    /// Whether only the time it was last modified changed, by a move of its records or its note to another group: clients
    /// hold that time, and upstream is not told.
    /// </summary>
    public bool OnlyStamped { get; init; }

    /// <summary>
    /// Whether a client may hold a document under the id of a created treatment after all: its record left a duplicate
    /// group that can have been joined without a word to clients (<see cref="Nocturne.Core.Contracts.Events.RecordTypeChange.Separated"/>).
    /// </summary>
    public bool MayBeHeld { get; init; }
}

/// <summary>What clients are to be told of a write, each treatment once.</summary>
internal sealed record ToldChanges(IReadOnlyList<ServedChange> Changes)
{
    public static ToldChanges None { get; } = new([]);

    /// <summary>The rows of each duplicate group that was read.</summary>
    public IReadOnlyList<IReadOnlyList<Guid>> Groups { get; init; } = [];

    /// <inheritdoc cref="ServedCopies.Untold"/>
    public IReadOnlySet<Guid> Untold { get; init; } = new HashSet<Guid>();

    /// <summary>The treatments reads serve no more.</summary>
    public IReadOnlyList<Treatment> Removed { get; init; } = [];
}

/// <summary>What a <see cref="CopyWrite"/> changed of the treatments reads serve, for the duplicate groups that were read.</summary>
/// <param name="Records">
/// The rows whose treatments <paramref name="Changes"/> speaks for. A written treatment named by one of them
/// that has no change there is served as it was.
/// </param>
/// <param name="Changes">The treatments to tell a client of; one may be named twice.</param>
/// <param name="Untold">
/// The rows the write inserted into a stored group that <paramref name="Changes"/> does not tell of: the writer's
/// history clamp hides its other records, or clients hold it under an id reads no longer serve it under. The records
/// written beside such a row are still to be told of.
/// </param>
internal sealed record ServedCopies(
    IReadOnlySet<Guid> Records, IReadOnlyList<ServedChange> Changes, IReadOnlySet<Guid> Untold)
{
    /// <summary>The rows of each duplicate group that was read.</summary>
    public IReadOnlyList<IReadOnlyList<Guid>> Groups { get; init; } = [];

    /// <summary>
    /// The carbs that were a treatment of their own before the write and are served in a meal of
    /// <see cref="Changes"/> since, marked deleted.
    /// </summary>
    public IReadOnlyList<Treatment> Removed { get; init; } = [];
}

/// <summary>The treatments reads serve some rows as, and the rows of each duplicate group they are in.</summary>
/// <param name="Served">The treatments.</param>
/// <param name="Groups">The groups.</param>
/// <param name="Gone">The ids the deleted ones of the rows were served under, but for those a record shown in their place is served under.</param>
/// <param name="InPlaceOf">
/// The rows reads show in place of a deleted one, or a Note or part of a dose that was part of its treatment, with the ids that one
/// can have been served under.
/// </param>
/// <param name="Folded">The carb intakes, Notes and parts of doses among the rows that are served in the treatment of another record.</param>
/// <param name="DoseParts">
/// The parts (<see cref="LegacyTreatmentTables.IsPartOfDose"/>) written with the dose that leads a treatment, by that dose.
/// </param>
internal sealed record ServedByRows(
    IReadOnlyList<Treatment> Served, IReadOnlyList<IReadOnlyList<Guid>> Groups, IReadOnlySet<string> Gone,
    IReadOnlyDictionary<Guid, IReadOnlySet<string>> InPlaceOf, IReadOnlySet<Guid> Folded, ILookup<Guid, Guid> DoseParts)
{
    /// <summary>The carb intakes served in a meal, as the treatment each is when it is served apart.</summary>
    public IReadOnlyDictionary<Guid, Treatment> CarbsApart { get; init; } = new Dictionary<Guid, Treatment>();

    /// <summary>
    /// The deleted carb intakes and parts of doses among the rows, and those of the meals the rows are in however long ago
    /// they were deleted, as the treatment each was when it was served apart.
    /// </summary>
    public IReadOnlyList<Treatment> GoneApart { get; init; } = [];
}

/// <summary>What a write changed of the treatments stored records are served as (<see cref="IV4ToLegacyProjectionService.GetReshapedAsync"/>).</summary>
/// <param name="Changes">
/// The treatments served otherwise since: under an id nothing was served under before, or as other records. One led
/// by a record that joined a stored duplicate group is left out, as clients may hold that group under another id
/// (<see cref="ServedCopies"/>), unless the write also deleted a record of that group.
/// </param>
/// <param name="Removed">The treatments served before under an id nothing is served under now, marked deleted.</param>
/// <param name="Served">The ids of the treatments served now that hold a record the write could change.</param>
internal sealed record ServedReshape(
    IReadOnlyList<ServedChange> Changes, IReadOnlyList<Treatment> Removed, IReadOnlySet<string> Served)
{
    public static ServedReshape None { get; } = new([], [], new HashSet<string>());
}

/// <summary>What reads serve for the treatments a write stored.</summary>
/// <param name="Served">The treatment served for each, in order, or <c>null</c> when reads serve nothing for it.</param>
/// <param name="BesideCopies">
/// The temp basals among them, by row, that are a hidden copy or start close enough to one to be its duplicate. One
/// is read back by its own row, so <paramref name="Served"/> shows it apart from its duplicate group.
/// </param>
internal sealed record TreatmentReadBack(IReadOnlyList<Treatment?> Served, IReadOnlySet<Guid> BesideCopies)
{
    /// <summary>
    /// The boluses among <see cref="Served"/>, by index, without the carbs of another time that upstream holds in a
    /// document of their own: sent with the bolus, those carbs would count twice there.
    /// </summary>
    public IReadOnlyDictionary<int, Treatment> WithoutCarbsApart { get; init; } = new Dictionary<int, Treatment>();
}
