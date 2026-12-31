using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;

namespace Nocturne.API.Services.V4;

/// <inheritdoc />
/// <remarks>
/// <para>
/// A target range schedule is listed while the migration's closing report would name it: no mg/dL
/// owner without a mmol one, and a low or high target at or under 22.2. An ISF schedule is listed while
/// the migration's <c>MaybeRawIsf</c> holds for it, or its store is a mmol one with an ISF under 9, and
/// its store has no dismiss. The rules are ported rather than shared because no project references the
/// migrations assembly at compile time.
/// </para>
/// <para>
/// The dismiss is the <see cref="IsfIsMgdlKey"/> key on every live therapy settings row of the store. A
/// re-upload writes those rows without it, which is fine: it writes the ISF with targets of its own
/// <c>timestamp</c> in one batch, which <c>MaybeRawIsf</c> already takes as proof.
/// </para>
/// <para>
/// <c>MaybeRawIsf</c> departs from the migration in one place: a target row written more than the
/// migration's one-minute window after the ISF is not proof of one batch. An upload writes both together,
/// but a hand edit of the targets keeps the store's <c>timestamp</c>, and would otherwise unlist an ISF
/// the owner has not corrected.
/// </para>
/// <para>
/// The Glooko connector once stored mmol/L values labelled mg/dL, and a person could copy such a profile. So a target
/// of either source from 0.5 to 22.2 is listed whatever its label, and an ISF in that band with it. Once the target is
/// corrected the ISF stays listed until it is corrected or dismissed. An ISF that never had such a target is not
/// listed, since it can be a real mg/dL one.
/// </para>
/// </remarks>
public sealed class RawMmolProfileDetector(INocturneDbContextFactory contexts) : IRawMmolProfileDetector
{
    /// <summary>The therapy settings <c>additional_properties</c> key of an ISF the owner says is mg/dL.</summary>
    public const string IsfIsMgdlKey = "isfIsMgdl";

    private const string AnyRawTarget =
        "(CASE WHEN jsonb_typeof(e->'Low') = 'number' THEN (e->'Low')::numeric <= 22.2 ELSE false END "
        + "OR CASE WHEN jsonb_typeof(e->'High') = 'number' THEN (e->'High')::numeric <= 22.2 ELSE false END)";

    private const string RawIsf =
        "CASE WHEN jsonb_typeof(e->'Value') = 'number' THEN (e->'Value')::numeric BETWEEN 0.5 AND 22.2 ELSE false END";

    private const string IsfUnder9 =
        "CASE WHEN jsonb_typeof(e->'Value') = 'number' THEN (e->'Value')::numeric < 9 ELSE false END";

    private const string MmolTarget =
        "(CASE WHEN jsonb_typeof(e->'Low') = 'number' THEN (e->'Low')::numeric BETWEEN 0.5 AND 22.2 ELSE false END "
        + "OR CASE WHEN jsonb_typeof(e->'High') = 'number' THEN (e->'High')::numeric BETWEEN 0.5 AND 22.2 ELSE false END)";

    private static string AsArray(string json) =>
        $"CASE WHEN jsonb_typeof({json}) = 'array' THEN {json} ELSE '[]'::jsonb END";

    private static string AnyRaw(string json, string test) =>
        $"EXISTS (SELECT 1 FROM jsonb_array_elements({AsArray(json)}) e WHERE {test})";

    /// <summary>
    /// Whether the store of <paramref name="row"/> has a row in <paramref name="live"/>, a <c>FROM</c> and
    /// <c>WHERE</c> over the alias <paramref name="of"/>. Each key is looked up in a set, which
    /// <see cref="HashEverySet"/> has the planner hash. An <c>EXISTS</c> over the two keys is planned from how many
    /// rows a tenant has under one profile name, and where that is guessed too low it reads the whole history of
    /// the profile for every row.
    /// </summary>
    /// <remarks>A null inside a hashed row comparison is searched for row by row, so both sides leave it out.</remarks>
    private static string InStoreOf(string row, string of, string live) => $"""
        (({row}.legacy_id IS NOT NULL
          AND {row}.legacy_id IN (SELECT {of}.legacy_id {live} AND {of}.legacy_id IS NOT NULL))
         OR ({row}.correlation_id IS NOT NULL
             AND ({row}.correlation_id, {row}.profile_name) IN (
                 SELECT {of}.correlation_id, {of}.profile_name {live} AND {of}.correlation_id IS NOT NULL)))
        """;

    private static string Owner(string alias, string units) =>
        InStoreOf(alias, "ts", $"FROM therapy_settings ts WHERE LIVE_ROWS(ts) AND {units}");

    private static string MmolOwner(string alias) => Owner(alias, "lower(ts.units) IN ('mmol', 'mmol/l')");

    private static string MgdlOwner(string alias) =>
        Owner(alias, "lower(COALESCE(ts.units, '')) NOT IN ('mmol', 'mmol/l')");

    /// <summary>
    /// The ids of the ISF schedules with a target row under the same <paramref name="key"/> that was not written with
    /// them or is raw itself. One ordered pass over both tables, for the reason <see cref="InStoreOf"/> gives.
    /// </summary>
    private static string IsfWithOtherTargets(string key, string columns) => $"""
        SELECT store.id FROM (
            SELECT k.id, k.isf_at, k.isf_written,
                   min(k.target_at) OVER store_rows AS first_target, max(k.target_at) OVER store_rows AS last_target,
                   max(k.target_written) OVER store_rows AS targets_written, bool_or(k.raw) OVER store_rows AS raw
            FROM (
                SELECT i.id, i.timestamp AS isf_at, i.sys_updated_at AS isf_written, i.legacy_id, i.correlation_id, i.profile_name,
                       NULL::timestamptz AS target_at, NULL::timestamptz AS target_written, false AS raw
                FROM sensitivity_schedules i
                WHERE LIVE_ROWS(i) AND i.{key} IS NOT NULL
                UNION ALL
                SELECT NULL, NULL, NULL, x.legacy_id, x.correlation_id, x.profile_name,
                       x.timestamp, x.sys_updated_at, {AnyRaw("x.entries_json", AnyRawTarget)}
                FROM target_range_schedules x
                WHERE LIVE_ROWS(x) AND x.{key} IS NOT NULL) k
            WINDOW store_rows AS (PARTITION BY {columns})) store
        WHERE store.id IS NOT NULL
          AND (store.first_target <> store.isf_at OR store.last_target <> store.isf_at
               OR store.targets_written > store.isf_written + interval '1 minute' OR store.raw)
        """;

    private const string CorrectedHere = $"additional_properties->>'{ProfileOrigins.CorrectedHereKey}' IS NOT NULL";

    private static string OfGlooko(string alias) =>
        $"COALESCE({alias}.data_source, '') IN ('{DataSources.GlookoConnector}', '{DataSources.ManualEntry}')";

    private static string MislabelledTarget(string target) =>
        $"({OfGlooko(target)} AND {AnyRaw($"{target}.entries_json", MmolTarget)})";

    private static readonly string ProvenIsf = $"""
        ({OfGlooko("si")} AND {AnyRaw("si.entries_json", RawIsf)}
         AND {InStoreOf("si", "x", $"FROM target_range_schedules x WHERE LIVE_ROWS(x) AND {MislabelledTarget("x")}")})
        """;

    /// <summary>
    /// An ISF whose target a person has corrected, or that an edit carried into a newer version of a profile entered in
    /// Nocturne. An edit there keeps each schedule the person did not change.
    /// </summary>
    private static readonly string LeftBehindIsf = $"""
        ({OfGlooko("si")} AND {AnyRaw("si.entries_json", RawIsf)} AND NOT (si.{CorrectedHere})
         AND ({InStoreOf("si", "x", $"FROM target_range_schedules x WHERE LIVE_ROWS(x) AND {OfGlooko("x")} AND x.{CorrectedHere}")}
              OR (si.data_source = '{DataSources.ManualEntry}'
                  AND si.profile_name IN (
                      SELECT x.profile_name FROM target_range_schedules x
                      WHERE LIVE_ROWS(x) AND x.data_source = '{DataSources.ManualEntry}'
                        AND ({MislabelledTarget("x")} OR x.{CorrectedHere})))))
        """;

    private static readonly string MaybeRawIsf = $"""
        ({AnyRaw("si.entries_json", RawIsf)}
         AND NOT ({MgdlOwner("si")} AND NOT {MmolOwner("si")})
         AND NOT ({InStoreOf("si", "x", "FROM target_range_schedules x WHERE LIVE_ROWS(x)")}
                  AND NOT (si.id IN ({IsfWithOtherTargets("legacy_id", "k.legacy_id")})
                           OR si.id IN ({IsfWithOtherTargets("correlation_id", "k.correlation_id, k.profile_name")}))))
        """;

    /// <summary>
    /// PostgreSQL hashes a set only when it expects it to fit <c>work_mem</c> times this, and else searches it end
    /// to end for every row. At the default of 2 that starts near 100,000 schedules. It is a limit, not a reservation.
    /// </summary>
    private const string HashEverySet = "SET LOCAL hash_mem_multiplier = 64";

    private static readonly string DetectSql = LiveRows.Expand($"""
        SELECT 'TargetRange' AS "Kind", tr.id AS "Id", tr.profile_name AS "ProfileName", tr.timestamp AS "Timestamp",
               tr.legacy_id AS "LegacyId", tr.correlation_id AS "CorrelationId", false AS "CanDismiss",
               tr.data_source AS "DataSource", COALESCE(tr.entries_json, '[]'::jsonb)::text AS "EntriesJson"
        FROM target_range_schedules tr
        WHERE LIVE_ROWS(tr)
          AND ({MislabelledTarget("tr")}
               OR (NOT ({MgdlOwner("tr")} AND NOT {MmolOwner("tr")}) AND {AnyRaw("tr.entries_json", AnyRawTarget)}))
        UNION ALL
        SELECT 'Sensitivity', si.id, si.profile_name, si.timestamp, si.legacy_id, si.correlation_id,
               {Owner("si", "true")} AND NOT {ProvenIsf},
               si.data_source, COALESCE(si.entries_json, '[]'::jsonb)::text
        FROM sensitivity_schedules si
        WHERE LIVE_ROWS(si)
          AND ({ProvenIsf}
               OR (({LeftBehindIsf} OR {MaybeRawIsf} OR ({MmolOwner("si")} AND {AnyRaw("si.entries_json", IsfUnder9)}))
                   AND NOT {Owner("si", $"ts.additional_properties->>'{IsfIsMgdlKey}' = 'true'")}))
        ORDER BY "Timestamp" DESC, "Kind" DESC, "ProfileName", "Id"
        """, "@tenant", "ts", "x", "tr", "si", "i");

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawMmolSchedule>> DetectAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.ExecuteInTransactionAsync(async token =>
        {
            await db.Database.ExecuteSqlRawAsync(HashEverySet, token);
            return await db.Database
                .SqlQueryRaw<Row>(DetectSql, new NpgsqlParameter("tenant", db.TenantId))
                .ToListAsync(token);
        }, ct: ct);

        return rows.Select(row => new RawMmolSchedule
        {
            Kind = row.Kind == "TargetRange" ? RawMmolScheduleKind.TargetRange : RawMmolScheduleKind.Sensitivity,
            Id = row.Id,
            ProfileName = row.ProfileName,
            Timestamp = row.Timestamp,
            LegacyId = row.LegacyId,
            CorrelationId = row.CorrelationId,
            Reason = row.Kind == "TargetRange" ? RawMmolReason.TargetInMmolBand : RawMmolReason.IsfMayBeMmol,
            CanDismiss = row.CanDismiss,
            CorrectedBySync = row.DataSource == DataSources.GlookoConnector,
            Entries = Entries(row.EntriesJson),
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> DismissIsfAsync(Guid sensitivityScheduleId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var isf = await db.SensitivitySchedules.AsNoTracking()
            .Where(s => s.Id == sensitivityScheduleId)
            .Select(s => new { s.LegacyId, s.CorrelationId, s.ProfileName })
            .FirstOrDefaultAsync(ct);
        if (isf is null)
            return false;

        var owners = await db.TherapySettings
            .Where(ts => (isf.LegacyId != null && ts.LegacyId == isf.LegacyId)
                || (isf.CorrelationId != null && ts.CorrelationId == isf.CorrelationId && ts.ProfileName == isf.ProfileName))
            .ToListAsync(ct);
        if (owners.Count == 0)
            return false;

        foreach (var owner in owners)
        {
            var properties = (owner.AdditionalPropertiesJson is { } json ? JsonNode.Parse(json) as JsonObject : null)
                ?? new JsonObject();
            properties[IsfIsMgdlKey] = true;
            owner.AdditionalPropertiesJson = properties.ToJsonString();
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    private static List<RawMmolScheduleEntry> Entries(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        return document.RootElement.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => new RawMmolScheduleEntry
            {
                Time = e.TryGetProperty("Time", out var time) && time.ValueKind == JsonValueKind.String
                    ? time.GetString()
                    : null,
                Low = Number(e, "Low"),
                High = Number(e, "High"),
                Value = Number(e, "Value"),
            })
            .ToList();
    }

    private static double? Number(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private sealed class Row
    {
        public string Kind { get; init; } = string.Empty;
        public Guid Id { get; init; }
        public string ProfileName { get; init; } = string.Empty;
        public DateTime Timestamp { get; init; }
        public string? LegacyId { get; init; }
        public Guid? CorrelationId { get; init; }
        public bool CanDismiss { get; init; }
        public string? DataSource { get; init; }
        public string EntriesJson { get; init; } = "[]";
    }
}
