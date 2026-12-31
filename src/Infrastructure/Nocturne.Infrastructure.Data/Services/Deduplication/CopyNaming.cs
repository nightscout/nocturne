using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>Names the live copies that reads hide behind a record, for a reader who asks.</summary>
/// <remarks>
/// The links show a history-clamped member which records are in a group whatever their time, so an id is named only once
/// its row was read under the reader's own policies.
/// </remarks>
internal static class CopyNaming
{
    internal static async Task NameAsync<TEntity, TModel>(
        NocturneDbContext ctx, RecordType recordType, IReadOnlyCollection<TModel> records,
        Expression<Func<TEntity, HiddenCopy>> toCopy, CancellationToken ct)
        where TEntity : class, IIdentified
        where TModel : class, IStandsForCopies
    {
        if (records.Count == 0 || ctx.IsShareContext)
            return;

        var links = await DuplicateGroupPrimaries.GroupLinksAsync(ctx, recordType, [.. records.Select(r => r.Id).Distinct()], ct);
        var groupOf = links.ToDictionary(l => l.RecordId, l => l.CanonicalId);
        var membersOf = links.ToLookup(l => l.CanonicalId);

        Guid[] others = [.. records.SelectMany(OthersOf).Select(l => l.RecordId).Distinct()];
        var readable = others.Length == 0
            ? []
            : await ctx.LookUpPlannedForAsync(others.Length, token => ctx.Set<TEntity>().AsNoTracking()
                .Where(e => others.Contains(e.Id))
                .Select(toCopy)
                .ToDictionaryAsync(c => c.Id, token), ct);

        foreach (var record in records)
        {
            var named = OthersOf(record).Where(l => readable.ContainsKey(l.RecordId)).ToList();
            record.HiddenCopies =
            [
                .. named.Where(l => !l.IsPrimary).Select(l => readable[l.RecordId]).OrderBy(c => c.Timestamp).ThenBy(c => c.Id),
            ];
            record.ShownAsId = named.Where(l => l.IsPrimary).Select(l => (Guid?)l.RecordId).FirstOrDefault();
        }

        // What the record itself says of its group: the copies when it is shown, the shown record when it is a copy.
        IEnumerable<GroupLink> OthersOf(TModel record)
        {
            if (!groupOf.TryGetValue(record.Id, out var group))
                return [];
            var shown = membersOf[group].Any(l => l.RecordId == record.Id && l.IsPrimary);
            return membersOf[group].Where(l => l.RecordId != record.Id && l.IsPrimary != shown);
        }
    }
}
