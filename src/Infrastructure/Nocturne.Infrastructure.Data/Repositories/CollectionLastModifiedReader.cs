using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary><see cref="ICollectionLastModifiedReader"/> over <see cref="V4RecordTables"/>, one context per call.</summary>
public class CollectionLastModifiedReader(INocturneDbContextFactory contexts) : ICollectionLastModifiedReader
{
    /// <inheritdoc/>
    public async Task<DateTime?> LastModifiedAsync(string collection, CancellationToken ct)
    {
        if (!V4RecordTables.LastModified.TryGetValue(collection, out var reads))
            throw new ArgumentOutOfRangeException(nameof(collection), collection, null);

        await using var db = await contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        DateTime? latest = null;
        foreach (var read in reads)
        {
            if (await read(db, ct) is { } stamp && (latest is null || stamp > latest))
                latest = stamp;
        }

        return latest;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// An erased row leaves only its <c>recreation_blocks</c>, whose policy hides them from a share. A re-import release
    /// (<see cref="Extensions.RecreationBlockStore.ReleaseAsync{TEntity}"/>) removes them, and with them the last trace
    /// of the delete.
    /// </remarks>
    public async Task<ProfileChange> ProfileChangeAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (db.IsShareContext)
            return new ProfileChange(null, Unreadable: true);

        var tables = V3CollectionTables.Collections[V3Collection.Profile].Entities
            .Select(type => db.Model.FindEntityType(type)!.GetTableName()!)
            .ToArray();
        var erased = await db.RecreationBlocks.AsNoTracking()
            .Where(b => tables.Contains(b.RecordTable))
            .MaxAsync(b => (DateTime?)b.DeletedAt, ct);
        var written = await LastModifiedAsync(ApplicationConstants.ApiRoutes.Native.Profile, ct);
        return new ProfileChange(new[] { erased, written }.Max());
    }
}
