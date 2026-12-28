using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Security;

/// <summary>
/// Builds the per-category public-share Row-Level-Security policy applied to every
/// tenant-scoped table, and resolves the tenant-scoped table set from the EF model.
/// The startup reconciler applies these policies and a guard test asserts the same set
/// is fully classified, so the C# category map (<c>ShareDataCategories</c>) and the live
/// database policies cannot drift.
/// </summary>
/// <remarks>
/// The policy narrows what <c>tenant_isolation</c> admits. It restricts a reader only on a setting that says so: a
/// connection that sets none, as one of a build from before the policy, reads as an owner rather than as no one, so a
/// rollback locks nobody out. <see cref="Interceptors.TenantConnectionInterceptor"/> writes the settings;
/// <see cref="Nocturne.Core.Contracts.Multitenancy.ICategoryReadContext"/> says what each means and when it is known.
/// </remarks>
public static class ShareRlsPolicy
{
    private static readonly string ClampInterval = $"interval '{HistoryClamp.WindowHours} hours'";

    /// <summary>Name of the RESTRICTIVE FOR SELECT policy applied to every tenant-scoped table.</summary>
    public const string PolicyName = "share_category_read";

    // Scope identifiers come from the Scope constants, never user input; the pattern is
    // belt-and-suspenders so a malformed one fails closed (throws) rather than being
    // interpolated into DDL. Table and column identifiers go through SqlIdentifier.
    private static readonly Regex ScopePattern = new(@"^[a-z]+\.[a-z]+$", RegexOptions.Compiled);

    /// <summary>
    /// Distinct table names of every <see cref="ITenantScoped"/> entity in the model,
    /// resolved from EF's relational mapping so a table named via <c>ToTable()</c> or a
    /// <c>[Table]</c> attribute is found either way. Ordinal-sorted for deterministic output.
    /// </summary>
    public static IReadOnlyList<string> TenantScopedTableNames(IModel model) =>
        model.GetEntityTypes()
            .Where(t => typeof(ITenantScoped).IsAssignableFrom(t.ClrType))
            .Select(t => t.GetTableName())
            .Where(n => n is not null)
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Idempotent DDL that enables RLS on the table and (re)creates the share-category policy.
    /// A non-share connection (<c>app.is_share</c> is not 'true') passes the category gate; a
    /// public share sees the table's rows only when <paramref name="governingScope"/> is present
    /// in <c>app.visible_categories</c>, and a table with no governing scope is hidden from shares
    /// but for its <paramref name="sharedRows"/>. When <paramref name="recencyColumn"/> is given, a
    /// history-clamped connection sees only rows from the last 24 hours. A share is clamped unless <c>app.share_full_history</c> is
    /// 'true' (fail-closed); any other connection is clamped only when <c>app.history_clamped</c>
    /// is 'true' (fail-open, so a connection that never sets it reads full history). The policy is
    /// FOR SELECT, which PostgreSQL also tests on the rows some writes give back: see
    /// <see cref="Extensions.HistoryClampLiftExtensions"/>.
    /// </summary>
    /// <param name="table">The snake_case table name.</param>
    /// <param name="governingScope">The OAuth read scope that unlocks the table for a share,
    /// or <c>null</c> when the table is hidden from shares.</param>
    /// <param name="recencyColumn">The timestamp column the 24-hour clamp applies to, or
    /// <c>null</c> when the table is exempt (catalog data with no per-row time).</param>
    /// <param name="spanEndColumn">For a table of spans, the end column the clamp applies to by
    /// overlap instead: a row whose end is null (still running) or inside the last 24 hours stays
    /// visible. Exclusive with <paramref name="recencyColumn"/>.</param>
    /// <param name="recencyIsUnixMillis">True when <paramref name="recencyColumn"/> holds Unix
    /// milliseconds rather than a timestamp.</param>
    /// <param name="parent">For a table whose rows are parts of a parent row, the parent it is
    /// clamped through: a row stays visible while the clamp shows its parent, by
    /// <paramref name="parentRecencyColumn"/> or by <paramref name="parentSpanEndColumn"/>, both
    /// timestamps. Exclusive with the table's own clamp columns.</param>
    /// <param name="parentRecencyColumn">The parent's recency column.</param>
    /// <param name="parentSpanEndColumn">The parent's span end column; exactly one of the two goes
    /// with <paramref name="parent"/>.</param>
    /// <param name="openSpanBound">With <paramref name="spanEndColumn"/>, how long a still-open span
    /// stays visible, counted from its start column.</param>
    /// <param name="spanEarlyEndColumn">With <paramref name="spanEndColumn"/>, a second column that can end the span
    /// first: the span ends at the earlier of the two that is set, so it stays visible while each is null or inside
    /// the last 24 hours.</param>
    /// <param name="sharedRows">For a table with no <paramref name="governingScope"/>, the rows a share
    /// granted their scope sees of it; every other row stays hidden from shares.</param>
    public static string BuildPolicySql(
        string table,
        string? governingScope,
        string? recencyColumn = null,
        string? spanEndColumn = null,
        bool recencyIsUnixMillis = false,
        ParentRecency? parent = null,
        string? parentRecencyColumn = null,
        string? parentSpanEndColumn = null,
        OpenSpanBound? openSpanBound = null,
        string? spanEarlyEndColumn = null,
        SharedRows? sharedRows = null)
    {
        if (sharedRows is not null)
        {
            if (governingScope is not null)
                throw new ArgumentException("A table a scope governs shows a share every row.", nameof(sharedRows));
            SqlIdentifier.Require(sharedRows.Column, nameof(sharedRows));
        }

        if (spanEarlyEndColumn is not null)
        {
            if (spanEndColumn is null || openSpanBound is not null)
                throw new ArgumentException("An early end column goes with a span end column and no open-span bound.", nameof(spanEarlyEndColumn));
            SqlIdentifier.Require(spanEarlyEndColumn, nameof(spanEarlyEndColumn));
        }

        if (openSpanBound is not null)
        {
            if (spanEndColumn is null)
                throw new ArgumentException("Only a span end column can bound an open span.", nameof(openSpanBound));
            if (openSpanBound.MaxOpenDays <= 0)
                throw new ArgumentException("An open-span bound needs a positive day count.", nameof(openSpanBound));
            SqlIdentifier.Require(openSpanBound.StartColumn, nameof(openSpanBound));
        }

        SqlIdentifier.Require(table, nameof(table));
        var shareScope = sharedRows is null ? governingScope : sharedRows.Scope;
        if (shareScope is not null && !ScopePattern.IsMatch(shareScope))
            throw new ArgumentException($"Unsafe scope identifier '{shareScope}'.", sharedRows is null ? nameof(governingScope) : nameof(sharedRows));
        if (recencyColumn is not null)
            SqlIdentifier.Require(recencyColumn, nameof(recencyColumn));
        if (spanEndColumn is not null)
            SqlIdentifier.Require(spanEndColumn, nameof(spanEndColumn));
        if (recencyColumn is not null && spanEndColumn is not null)
            throw new ArgumentException("A table is clamped by a recency column or a span end column, not both.");
        if (recencyIsUnixMillis && recencyColumn is null)
            throw new ArgumentException("Only a recency column can hold Unix milliseconds.", nameof(recencyIsUnixMillis));
        if (parent is not null)
        {
            if (recencyColumn is not null || spanEndColumn is not null)
                throw new ArgumentException("A table clamped through its parent has no clamp column of its own.", nameof(parent));
            if ((parentRecencyColumn is null) == (parentSpanEndColumn is null))
                throw new ArgumentException("A parent clamp needs the parent's recency column or its span end column.", nameof(parent));
            SqlIdentifier.Require(parent.Table, nameof(parent));
            SqlIdentifier.Require(parent.ForeignKeyColumn, nameof(parent));
            SqlIdentifier.Require((parentRecencyColumn ?? parentSpanEndColumn)!, nameof(parent));
        }
        else if (parentRecencyColumn is not null || parentSpanEndColumn is not null)
        {
            throw new ArgumentException("A parent clamp column needs a parent.", nameof(parent));
        }

        const string notShare = "current_setting('app.is_share', true) IS DISTINCT FROM 'true'";
        var granted = $"'{shareScope}' = ANY(string_to_array(current_setting('app.visible_categories', true), ','))";
        var usingExpr = shareScope is null
            ? OncePerQuery(notShare)
            : sharedRows is null
                ? OncePerQuery($"{notShare} OR {granted}")
                : $"({OncePerQuery(notShare)} OR (\"{sharedRows.Column}\" = '{sharedRows.Category}' AND {OncePerQuery(granted)}))";

        var windowStart = recencyIsUnixMillis
            ? $"(extract(epoch from now() - {ClampInterval}) * 1000)::bigint"
            : $"now() - {ClampInterval}";

        var recent = recencyColumn is not null
            ? $"\"{recencyColumn}\" >= {windowStart}"
            : spanEndColumn is null
                ? null
                : spanEarlyEndColumn is not null
                    ? $"((\"{spanEndColumn}\" IS NULL OR \"{spanEndColumn}\" >= now() - {ClampInterval})" +
                      $" AND (\"{spanEarlyEndColumn}\" IS NULL OR \"{spanEarlyEndColumn}\" >= now() - {ClampInterval}))"
                    : openSpanBound is null
                        ? $"(\"{spanEndColumn}\" IS NULL OR \"{spanEndColumn}\" >= now() - {ClampInterval})"
                        : $"((\"{spanEndColumn}\" IS NULL AND \"{openSpanBound.StartColumn}\" >= now() - interval '{openSpanBound.MaxOpenDays} days')" +
                          $" OR \"{spanEndColumn}\" >= now() - {ClampInterval})";

        // IS [NOT] DISTINCT FROM keeps the clamp test non-null when a GUC is unset, so an
        // unset app.history_clamped leaves a non-share unclamped instead of hiding the row.
        var unclamped = OncePerQuery(
            "NOT ((current_setting('app.is_share', true) IS NOT DISTINCT FROM 'true'" +
            " AND current_setting('app.share_full_history', true) IS DISTINCT FROM 'true')" +
            " OR current_setting('app.history_clamped', true) IS NOT DISTINCT FROM 'true')");

        if (recent is not null)
        {
            // "timestamp" is quoted: it is a type keyword in PostgreSQL.
            usingExpr += $" AND ({unclamped} OR {recent})";
        }
        else if (parent is not null)
        {
            // The subquery reads the parent under the parent's own policies. The child's column is
            // table-qualified: unqualified, a parent column of the same name would shadow it. The
            // clamp test comes first so an unclamped reader is not sent into the subquery.
            var parentShown = parentRecencyColumn is not null
                ? $"p.\"{parentRecencyColumn}\" >= now() - {ClampInterval}"
                : $"(p.\"{parentSpanEndColumn}\" IS NULL OR p.\"{parentSpanEndColumn}\" >= now() - {ClampInterval})";
            usingExpr += $" AND ({unclamped} OR EXISTS (SELECT 1 FROM {parent.Table} p" +
                $" WHERE p.tenant_id = {table}.tenant_id AND p.id = {table}.\"{parent.ForeignKeyColumn}\" AND {parentShown}))";
        }

        return $"""
            ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS {PolicyName} ON {table};
            CREATE POLICY {PolicyName} ON {table} AS RESTRICTIVE FOR SELECT USING ({usingExpr});
            """;
    }

    /// <summary>
    /// Wraps a test of the connection's settings in a sub-select that reads no column, which PostgreSQL
    /// evaluates once per query; written bare in a policy, it is evaluated again for every row read, which
    /// made a year of sensor glucose four to six times slower. <c>tenant_isolation</c> stays bare: beside the
    /// <c>tenant_id</c> filter every EF tenant query carries, PostgreSQL tests its setting once.
    /// <c>CASE … IS NOT NULL</c> rather than the bare sub-select because the planner guesses that an
    /// unknown boolean halves the rows and that an <c>IS NOT NULL</c> keeps nearly all of them, which is
    /// right for every reader but a share or a clamped member. A null test reads as false, as in a policy.
    /// </summary>
    private static string OncePerQuery(string settingsTest) =>
        $"(SELECT CASE WHEN {settingsTest} THEN true END) IS NOT NULL";

    /// <summary>
    /// The comment the reconciler leaves on a policy it made: a hash of the DDL that made it and a
    /// hash of the expression PostgreSQL stored for it (<c>pg_policy.polqual</c> as text). The reconciler leaves a table alone while
    /// both still match, so a policy changed by hand (its stored expression no longer matches) or
    /// a build that would write a different one (its DDL no longer matches) is made again.
    /// </summary>
    public static string Stamp(string sql, string storedExpression) =>
        $"nocturne {Hash(sql)} {Hash(storedExpression)}";

    private static string Hash(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..32];
}
