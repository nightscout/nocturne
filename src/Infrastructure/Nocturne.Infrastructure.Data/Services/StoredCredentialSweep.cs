using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services;

/// <inheritdoc cref="IStoredCredentialSweep"/>
/// <remarks>
/// The keys are removed in the statement (<c>jsonb #-</c>), so an edit at the same time is not lost. The audit log keeps
/// the columns as JSON in a text, which no such operator reaches: its row is rewritten from the text that was read, and
/// nothing else rewrites one.
/// </remarks>
public sealed class StoredCredentialSweep(INocturneDbContextFactory contexts, ILegacyReadCacheInvalidation caches) : IStoredCredentialSweep
{
    private sealed record Table(string Name, string Column, IReadOnlyList<IReadOnlyList<string>> Paths, Type Model, string? Only = null);

    private static readonly IReadOnlyList<string> OfTreatment = [UploadedRest.Key, UploadedRest.FieldsKey];

    /// <summary>A position in the list is saved in a cursor: only append.</summary>
    private static readonly Table[] Tables =
    [
        new("boluses", "additional_properties", [OfTreatment], typeof(Bolus)),
        new("carb_intakes", "additional_properties", [OfTreatment], typeof(CarbIntake)),
        new("bg_checks", "additional_properties", [OfTreatment], typeof(BGCheck)),
        new("notes", "additional_properties", [OfTreatment], typeof(Note)),
        new("device_events", "additional_properties", [OfTreatment], typeof(DeviceEvent)),
        new("bolus_calculations", "additional_properties", [OfTreatment], typeof(BolusCalculation)),
        new("temp_basals", "additional_properties", [OfTreatment], typeof(TempBasal)),
        new("profile_activations", "additional_properties", [OfTreatment], typeof(ProfileActivation)),
        new("state_spans", "metadata", [OfTreatment, ["additionalProperties"]], typeof(StateSpan)),
        new("device_status_extras", "extras", [[]], typeof(DeviceStatusExtras)),
        new("therapy_settings", "additional_properties", [["extensionData"]], typeof(TherapySettings)),
        new("rejected_uploads", "payload", [[]], typeof(RejectedUpload), Only: "record_type = 'treatment'"),
        new(AuditLog, "changes", [], typeof(MutationAuditLogEntity)),
    ];

    private const string AuditLog = "mutation_audit_log";

    public int TableCount => Tables.Length;

    private sealed record Row(Guid Id, string? Document);

    public async Task<StoredCredentialPage> ReadAsync(int table, Guid after, int pageSize, CancellationToken ct = default)
    {
        var from = Tables[table];
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.Database.SqlQueryRaw<Row>(
            $$"""
            SELECT id AS "Id", CASE WHEN {{Holds(from)}} THEN {{from.Column}}::text END AS "Document"
            FROM {{from.Name}}
            WHERE tenant_id = {0} AND id > {1}{{(from.Only is null ? "" : " AND " + from.Only)}}
            ORDER BY id LIMIT {2}
            """, db.TenantId, after, pageSize).ToListAsync(ct);

        var values = new HashSet<string>(StringComparer.Ordinal);
        var holding = rows.Where(row => row.Document is { } document && Found(from, document, values)).Select(row => row.Id).ToList();
        return new StoredCredentialPage(rows.Count == 0 ? null : rows[^1].Id, holding, [.. values]);
    }

    public async Task<int> RemoveAsync(int table, StoredCredentialPage page, CancellationToken ct = default)
    {
        if (page.Holding.Count == 0)
            return 0;

        var from = Tables[table];
        await using var db = await contexts.CreateAsync(ct);
        var removed = from.Name == AuditLog
            ? await RewriteAuditAsync(db, page.Holding, ct)
            : await db.Database.ExecuteSqlRawAsync(
                $$"""
                UPDATE {{from.Name}} SET {{from.Column}} = {{from.Column}}{{string.Concat(from.Paths.SelectMany(Keys).Select(key => " #- " + key))}}
                WHERE tenant_id = {0} AND id = ANY({1}) AND ({{Holds(from)}})
                """, [db.TenantId, page.Holding.ToArray()], ct);
        if (removed > 0)
            await caches.WrittenAsync([from.Model]);
        return removed;
    }

    private static async Task<int> RewriteAuditAsync(NocturneDbContext db, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var rewritten = 0;
        foreach (var row in await db.MutationAuditLog.AsNoTracking().Where(a => ids.Contains(a.Id)).Select(a => new { a.Id, a.ChangesJson }).ToListAsync(ct))
        {
            if (row.ChangesJson is not { } recorded || AuditedCredentials.Take(recorded, found: null) is not { } changes)
                continue;
            rewritten += await db.MutationAuditLog.Where(a => a.Id == row.Id)
                .ExecuteUpdateAsync(a => a.SetProperty(e => e.ChangesJson, changes), ct);
        }

        return rewritten;
    }

    /// <summary>The credentials <paramref name="document"/> holds, added to <paramref name="values"/> when they are texts.</summary>
    private static bool Found(Table table, string document, HashSet<string> values) => (table.Name == AuditLog
        ? AuditedCredentials.Take(document, values)
        : HoldsUploadedFieldsAttribute.Take(document, table.Paths, values)) is not null;

    /// <summary>
    /// Whether the column holds a key to remove. The audit log keeps its documents as texts, so a quote in one is
    /// escaped, and a row that only resembles one is told apart after it is read.
    /// </summary>
    private static string Holds(Table table) => table.Name == AuditLog
        ? string.Join(" OR ", UploadedCredentials.Names.Select(name => $"{table.Column}::text LIKE '%\\\\\"{name}\\\\\"%'"))
        : string.Join(" OR ", table.Paths.Select(path =>
            $"(jsonb_typeof({table.Column} #> {Path(path)}) = 'object' AND jsonb_exists_any({table.Column} #> {Path(path)}, {Path(UploadedCredentials.Names)}))"));

    private static IEnumerable<string> Keys(IReadOnlyList<string> path) => UploadedCredentials.Names.Select(name => Path([.. path, name]));

    /// <summary>A path as an array, whose braces the parameters of a raw query do not take for theirs.</summary>
    private static string Path(IReadOnlyList<string> keys) =>
        $"ARRAY[{string.Join(',', keys.Select(key => $"'{key}'"))}]::text[]";
}
