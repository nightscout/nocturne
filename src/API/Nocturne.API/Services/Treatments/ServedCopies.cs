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
/// <param name="RemovedCarbs">The stored carbs it deleted because the treatment they were part of no longer has any.</param>
internal sealed record CopyWrite(
    LinkedCopies Linked, IReadOnlySet<Guid> Inserted, IReadOnlySet<Guid> Updated, ILookup<Type, Guid> Unshown,
    IReadOnlyList<CarbIntake> RemovedCarbs);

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

/// <summary>A treatment as reads serve it after a write, and whether a client that held what reads served before holds none under its id.</summary>
internal sealed record ServedChange(Treatment Served, bool Created);

/// <summary>What clients are to be told of a write, each treatment once.</summary>
internal sealed record ToldChanges(IReadOnlyList<ServedChange> Changes)
{
    /// <summary>The rows of each duplicate group that was read.</summary>
    public IReadOnlyList<IReadOnlyList<Guid>> Groups { get; init; } = [];

    /// <inheritdoc cref="ServedCopies.Untold"/>
    public IReadOnlySet<Guid> Untold { get; init; } = new HashSet<Guid>();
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
}

/// <summary>The treatments reads serve some rows as, and the rows of each duplicate group they are in.</summary>
internal sealed record ServedRows(IReadOnlyList<Treatment> Served, IReadOnlyList<IReadOnlyList<Guid>> Groups);

/// <summary>What reads serve for the treatments a write stored.</summary>
/// <param name="Served">The treatment served for each, in order, or <c>null</c> when reads serve nothing for it.</param>
/// <param name="BesideCopies">
/// The temp basals among them, by row, that are a hidden copy or start close enough to one to be its duplicate. One
/// is read back by its own row, so <paramref name="Served"/> shows it apart from its duplicate group.
/// </param>
internal sealed record TreatmentReadBack(IReadOnlyList<Treatment?> Served, IReadOnlySet<Guid> BesideCopies);
