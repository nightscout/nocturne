using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.Infrastructure.Data.Services;

/// <inheritdoc cref="IStoredCredentialSweep"/>
/// <remarks>
/// <para>
/// The keys are removed in the statement (<c>jsonb #-</c>), so an edit at the same time is not lost. Two tables keep a
/// document as a text inside their JSON, which no such operator reaches (<see cref="Table.Take"/>). A row of theirs is
/// written back only while it is what was read: a permanent delete empties the audit rows of its record, and the write
/// must not bring them back. A row that changed is left to the next pass.
/// </para>
/// <para>
/// A page is read in the order of an index that starts with the tenant, as <c>TenantHistoryKeyset</c> does, so it costs
/// the same however small the tenant's share of the table is.
/// </para>
/// </remarks>
public sealed class StoredCredentialSweep(INocturneDbContextFactory contexts, IRecordChangePublisher changes) : IStoredCredentialSweep
{
    /// <param name="Name">The table.</param>
    /// <param name="Column">Its JSON column.</param>
    /// <param name="Paths">The objects of the column that hold the fields of an uploaded document.</param>
    /// <param name="Model">The model whose cached reads are cleared after a write.</param>
    private sealed record Table(string Name, string Column, IReadOnlyList<IReadOnlyList<string>> Paths, Type Model)
    {
        /// <summary>The column a tenant's rows are walked by, which an index holds after the tenant.</summary>
        public string Order { get; init; } = "sys_updated_at";

        /// <summary>What says that a row may hold a credential, for a table with <see cref="Take"/>.</summary>
        public string? MayHold { get; init; }

        /// <summary>The document without its credentials, or null when it holds none.</summary>
        public Func<string, ISet<string>?, string?>? Take { get; init; }
    }

    private static readonly IReadOnlyList<string> OfTreatment = [UploadedRest.Key, UploadedRest.FieldsKey];

    private static readonly string AnyName = string.Join('|', UploadedCredentials.Names);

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
        new("rejected_uploads", "payload", [], typeof(RejectedUpload))
        {
            Order = "last_seen_at",
            MayHold = $"record_type = 'treatment' AND (jsonb_exists_any(payload, {Path(UploadedCredentials.Names)}) OR payload ->> '{RefusedPayloadCredentials.ExcerptKey}' ~ '\"({AnyName})\":')",
            Take = RefusedPayloadCredentials.Take,
        },
        // Its documents are texts, so a quote in one is escaped.
        new("mutation_audit_log", "changes", [], typeof(MutationAuditLogEntity))
        {
            Order = "created_at",
            MayHold = $@"changes::text ~ '\\""({AnyName})\\""'",
            Take = AuditedCredentials.Take,
        },
    ];

    public int TableCount => Tables.Length;

    private sealed record Row(Guid Id, DateTime At, string? Document);

    public async Task<StoredCredentialPage> ReadAsync(
        int table, StoredCredentialPosition? after, int pageSize, CancellationToken ct = default)
    {
        var from = Tables[table];
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.Database.SqlQueryRaw<Row>(
            $$"""
            SELECT id AS "Id", {{from.Order}} AS "At", CASE WHEN {{Holds(from)}} THEN {{from.Column}}::text END AS "Document"
            FROM {{from.Name}}
            WHERE tenant_id = {0} AND ({{from.Order}}, id) > ({1}, {2})
            ORDER BY {{from.Order}}, id LIMIT {3}
            """, db.TenantId, after?.At.UtcDateTime ?? TenantHistoryKeyset.StartAt, after?.Id ?? Guid.Empty, pageSize).ToListAsync(ct);

        var values = new HashSet<string>(StringComparer.Ordinal);
        var holding = rows.Where(row => row.Document is { } document && Taken(from, document, values) is not null).Select(row => row.Id).ToList();
        return new StoredCredentialPage(
            rows.Count == 0 ? null : new StoredCredentialPosition(new DateTimeOffset(rows[^1].At, TimeSpan.Zero), rows[^1].Id), holding, [.. values]);
    }

    public async Task<int> RemoveAsync(int table, StoredCredentialPage page, CancellationToken ct = default)
    {
        if (page.Holding.Count == 0)
            return 0;

        var from = Tables[table];
        await using var db = await contexts.CreateAsync(ct);
        var removed = from.Take is not null
            ? await WriteBackAsync(db, from, page.Holding, ct)
            : await db.Database.ExecuteSqlRawAsync(
                $$"""
                UPDATE {{from.Name}} SET {{from.Column}} = {{from.Column}}{{string.Concat(from.Paths.SelectMany(Keys).Select(key => " #- " + key))}}
                WHERE tenant_id = {0} AND id = ANY({1}) AND ({{Holds(from)}})
                """, [db.TenantId, page.Holding.ToArray()], ct);
        if (removed > 0)
            await changes.PublishAsync(RecordsChanged.Written([from.Model]), CancellationToken.None);
        return removed;
    }

    private static async Task<int> WriteBackAsync(NocturneDbContext db, Table table, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<Row>(
            $$"""
            SELECT id AS "Id", {{table.Order}} AS "At", {{table.Column}}::text AS "Document" FROM {{table.Name}}
            WHERE tenant_id = {0} AND id = ANY({1})
            """, db.TenantId, ids.ToArray()).ToListAsync(ct);
        var written = 0;
        foreach (var row in rows)
        {
            if (row.Document is not { } read || Taken(table, read, found: null) is not { } without)
                continue;
            written += await db.Database.ExecuteSqlRawAsync(
                $$"""
                UPDATE {{table.Name}} SET {{table.Column}} = {2}::jsonb
                WHERE tenant_id = {0} AND id = {1} AND {{table.Column}} = {3}::jsonb
                """, [db.TenantId, row.Id, without, read], ct);
        }

        return written;
    }

    /// <summary><paramref name="document"/> without its credentials, or null when it holds none. Those that are texts are added to <paramref name="found"/>.</summary>
    private static string? Taken(Table table, string document, ISet<string>? found) =>
        table.Take is { } take ? take(document, found) : HoldsUploadedFieldsAttribute.Take(document, table.Paths, found);

    /// <summary>Whether the column holds a key to remove. An array holds its texts as keys, so only an object is asked.</summary>
    private static string Holds(Table table) => table.MayHold ?? string.Join(" OR ", table.Paths.Select(path =>
        $"(jsonb_typeof({table.Column} #> {Path(path)}) = 'object' AND jsonb_exists_any({table.Column} #> {Path(path)}, {Path(UploadedCredentials.Names)}))"));

    private static IEnumerable<string> Keys(IReadOnlyList<string> path) => UploadedCredentials.Names.Select(name => Path([.. path, name]));

    /// <summary>A path as an array, whose braces the parameters of a raw query do not take for theirs.</summary>
    private static string Path(IReadOnlyList<string> keys) =>
        $"ARRAY[{string.Join(',', keys.Select(key => $"'{key}'"))}]::text[]";
}
