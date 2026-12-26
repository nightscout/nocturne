using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Bulk updates of a legacy id, which run around the save that keeps its hashes (<see cref="IWireHashedKey"/>).</summary>
internal static class WireHashedKeyExtensions
{
    /// <summary>Writes <paramref name="legacyId"/> onto <paramref name="rows"/>, with its hashes on a table that keeps them.</summary>
    /// <param name="rows">The rows to key.</param>
    /// <param name="legacyId">The id in the form it is stored in.</param>
    /// <param name="ct">Cancels the update.</param>
    public static Task<int> RekeyAsync<TEntity>(this IQueryable<TEntity> rows, string legacyId, CancellationToken ct)
        where TEntity : class, ILegacyIdentified
    {
        var hash = MongoObjectId.HashOf(legacyId);
        var carbsHash = PreBolusSplit.WriteBackCarbsHash(legacyId);
        return rows.ExecuteUpdateAsync(
            set =>
            {
                set.SetProperty(e => e.LegacyId, legacyId);
                if (typeof(IWireHashedKey).IsAssignableFrom(typeof(TEntity)))
                    set.SetProperty(e => EF.Property<string?>(e, nameof(IWireHashedKey.LegacyIdHash)), hash);
                if (typeof(TEntity) == typeof(CarbIntakeEntity))
                    set.SetProperty(e => EF.Property<string?>(e, nameof(CarbIntakeEntity.SplitCarbsHash)), carbsHash);
            },
            ct);
    }
}
