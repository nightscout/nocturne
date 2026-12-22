using Nocturne.Core.Models;

namespace Nocturne.API.Services.Treatments;

/// <summary>A write that left records as copies reads hide.</summary>
/// <param name="Hidden">The rows it hid, whether it wrote them or only replaced them as the row shown, by model.</param>
/// <param name="Inserted">The rows it inserted.</param>
/// <param name="Updated">The stored rows it wrote over.</param>
internal sealed record CopyWrite(ILookup<Type, Guid> Hidden, IReadOnlySet<Guid> Inserted, IReadOnlySet<Guid> Updated);

/// <summary>A treatment as reads serve it after a write, and whether a client that held what reads served before holds none under its id.</summary>
internal sealed record ServedChange(Treatment Served, bool Created);

/// <summary>What a <see cref="CopyWrite"/> changed of the treatments reads serve.</summary>
/// <param name="Records">
/// The rows whose treatments <paramref name="Changes"/> speaks for. A written treatment named by one of them
/// that has no change there is served as it was.
/// </param>
/// <param name="Changes">The treatments to tell a client of; one may be named twice.</param>
internal sealed record ServedCopies(IReadOnlySet<Guid> Records, IReadOnlyList<ServedChange> Changes);
