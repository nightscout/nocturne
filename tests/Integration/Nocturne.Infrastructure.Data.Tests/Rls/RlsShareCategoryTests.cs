using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// Behavioural assertions that the per-category public-share RLS policy
/// (<see cref="ShareRlsPolicy.PolicyName"/>) actually enforces category visibility in
/// PostgreSQL: a public share (<c>app.is_share</c>='true') sees a governed table only when
/// its scope is in <c>app.visible_categories</c>, a hidden table is never visible to a share, a partly
/// shared one only in the rows <see cref="ShareDataCategories.PartlySharedTables"/> names,
/// a share with no/empty CSV is denied all categorized data (fail-closed), and a non-share
/// owner sees everything. Uses raw Npgsql so the assertions cover what Postgres does, not EF.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class RlsShareCategoryTests
{
    private readonly RlsCompletenessFixture _fx;

    // A governed table (stepcount.read) and a hidden table (no governing scope), both with
    // simple NOT NULL columns. The rules are about category gating, not the data itself.
    private const string GovernedTable = "step_counts";
    private const string GovernedScope = "stepcount.read";
    private const string HiddenTable = "clock_faces";
    // boluses/treatments.read is the category that originally leaked to glucose-only shares.
    private const string TreatmentTable = "boluses";

    public RlsShareCategoryTests(RlsCompletenessFixture fx) => _fx = fx;

    [Fact]
    public async Task Share_WithMatchingCategory_SeesGovernedTable_ButNotHidden()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: GovernedScope);

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(1,
            "a share granted stepcount.read must see step_counts rows");
        (await CountAsync(conn, HiddenTable, tenant)).Should().Be(0,
            "a hidden table (no governing scope) is never visible to a share");
    }

    [Fact]
    public async Task Share_TreatmentsScope_SeesBoluses_ButGlucoseShareDoesNot()
    {
        // The exact category that originally leaked: a treatments share sees boluses; a
        // glucose-only share must not. Proves the treatments.read -> boluses map wiring,
        // independent of the stepcount.read path the other tests exercise.
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();

        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: Scope.TreatmentsRead);
        (await CountAsync(conn, TreatmentTable, tenant)).Should().Be(1,
            "a share granted treatments.read must see boluses");

        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: Scope.GlucoseRead);
        (await CountAsync(conn, TreatmentTable, tenant)).Should().Be(0,
            "a glucose-only share must not see boluses (the original leak)");
    }

    [Fact]
    public async Task Share_WithNonMatchingCategory_IsDeniedGovernedTable()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: Scope.GlucoseRead);

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(0,
            "a glucose-only share must not see stepcount data");
    }

    [Fact]
    public async Task Share_WithEmptyCsv_IsDeniedAllCategorized_FailClosed()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: string.Empty);

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(0,
            "a share with no resolved categories must be denied all categorized data (fail-closed)");
        (await CountAsync(conn, HiddenTable, tenant)).Should().Be(0);
    }

    [Fact]
    public async Task NonShare_Owner_SeesEverything()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        // is_share='false' (or unset) — the owner is never restricted by the share policy.
        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty);

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(1, "the owner sees their own stepcount data");
        (await CountAsync(conn, HiddenTable, tenant)).Should().Be(1, "the owner sees their own hidden-category data");
    }

    [Fact]
    public async Task Share_HiddenTable_IsDeniedEvenWithBroadCategories()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true,
            visibleCategories: "glucose.read,treatments.read,stepcount.read,devices.read");

        (await CountAsync(conn, HiddenTable, tenant)).Should().Be(0,
            "a hidden table has no governing scope, so no granted category can unlock it");
    }

    [Fact]
    public async Task Share_WithoutFullHistory_IsClampedTo24Hours()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await SeedOldGovernedRowAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();

        // No app.share_full_history set — the clamp must apply (fail-closed).
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: GovernedScope);
        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(1,
            "a share without full history sees only rows from the last 24 hours");

        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty);
        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(2,
            "the owner is never clamped");
    }

    [Fact]
    public async Task Share_WithFullHistory_SeesOldRows()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await SeedOldGovernedRowAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: GovernedScope,
            fullHistory: true);

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(2,
            "a full-history share sees rows older than 24 hours");
    }

    [Fact]
    public async Task NonShare_HistoryClamped_SeesOnlyTheLast24Hours()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await SeedOldGovernedRowAsync(tenant);
        await SeedOldBolusAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty,
            historyClamped: "true");

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(1,
            "a clamped member sees only the step_counts rows from the last 24 hours");
        (await CountAsync(conn, TreatmentTable, tenant)).Should().Be(1,
            "a clamped member sees only the boluses from the last 24 hours");
        (await CountAsync(conn, HiddenTable, tenant)).Should().Be(1,
            "a table with no recency column is never clamped, so a clamped member sees it in full");
    }

    [Theory]
    [InlineData("false")]
    [InlineData(null)]
    public async Task NonShare_NotHistoryClamped_SeesFullHistory(string? historyClamped)
    {
        // Fail-open: a connection that never sets app.history_clamped is not clamped.
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await SeedOldGovernedRowAsync(tenant);
        await SeedOldBolusAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty,
            historyClamped: historyClamped);

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(2);
        (await CountAsync(conn, TreatmentTable, tenant)).Should().Be(2);
    }

    [Theory]
    [InlineData("false")]
    [InlineData(null)]
    public async Task Share_WithoutFullHistory_IsClampedWhateverHistoryClampedSays(string? historyClamped)
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await SeedOldGovernedRowAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: GovernedScope,
            historyClamped: historyClamped);

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(1,
            "a share's clamp is fail-closed on share_full_history alone");
    }

    [Fact]
    public async Task Share_WithFullHistory_IsNotClampedWhenHistoryClampedIsFalse()
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await SeedOldGovernedRowAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: GovernedScope,
            fullHistory: true, historyClamped: "false");

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(2);
    }

    [Fact]
    public async Task Share_WithFullHistory_IsClampedWhenHistoryClampedIsTrue()
    {
        // The member clamp ORs into the clamp test, so it narrows even a full-history share.
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant);
        await SeedOldGovernedRowAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: GovernedScope,
            fullHistory: true, historyClamped: "true");

        (await CountAsync(conn, GovernedTable, tenant)).Should().Be(1);
    }

    /// <summary>
    /// Spans are clamped by overlap: a profile switch still running from three days ago stays visible to
    /// a clamped member, so the therapy resolvers still find it; one that ended two days ago does not.
    /// </summary>
    [Fact]
    public async Task NonShare_HistoryClamped_SeesStateSpansOverlappingTheLast24Hours()
    {
        var tenant = Guid.NewGuid();
        await SeedStateSpansAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty,
            historyClamped: "true");

        (await StateSpanStatesAsync(conn, tenant)).Should().BeEquivalentTo(
            new[] { "running-since-3-days", "ended-1-hour-ago" },
            "a clamped member sees spans overlapping the last 24 hours, not one that ended two days ago");

        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty,
            historyClamped: "false");
        (await StateSpanStatesAsync(conn, tenant)).Should().HaveCount(3, "an unclamped member sees every span");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Share_WithGlucose_SeesOnlyTheMarkedPeriodsOfItsWindow(bool fullHistory)
    {
        var tenant = Guid.NewGuid();
        await SeedStateSpansAsync(tenant);
        await SeedMarkedPeriodsAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true,
            visibleCategories: "glucose.read,treatments.read,stepcount.read,devices.read", fullHistory: fullHistory);

        string[] inWindow = ["marked-running", "marked-ended-1-hour-ago"];
        (await StateSpanStatesAsync(conn, tenant)).Should().BeEquivalentTo(
            fullHistory ? [.. inWindow, "marked-ended-2-days-ago"] : inWindow,
            "a profile or an override is never a share's, running or not");
    }

    [Theory]
    [InlineData("treatments.read,stepcount.read,devices.read")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Share_WithoutGlucose_SeesNoStateSpan(string? visibleCategories)
    {
        var tenant = Guid.NewGuid();
        await SeedStateSpansAsync(tenant);
        await SeedMarkedPeriodsAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(
            conn, tenant, isShare: true, visibleCategories: visibleCategories ?? string.Empty, fullHistory: true);
        if (visibleCategories is null)
            await conn.ExecuteAsync("RESET app.visible_categories");

        (await StateSpanStatesAsync(conn, tenant)).Should().BeEmpty();
    }

    /// <summary>
    /// Profile activations are clamped by overlap as spans are: a permanent switch still running from
    /// three days ago is what a clamped member's profile resolves to.
    /// </summary>
    [Fact]
    public async Task NonShare_HistoryClamped_SeesProfileActivationsOverlappingTheLast24Hours()
    {
        var tenant = Guid.NewGuid();
        await SeedProfileActivationsAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty,
            historyClamped: "true");
        (await ProfileActivationNamesAsync(conn, tenant)).Should().BeEquivalentTo(
            new[] { "running-since-3-days", "ended-1-hour-ago" });

        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty,
            historyClamped: "false");
        (await ProfileActivationNamesAsync(conn, tenant)).Should().HaveCount(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Share_SeesNoProfileActivations(bool fullHistory)
    {
        var tenant = Guid.NewGuid();
        await SeedProfileActivationsAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true,
            visibleCategories: "glucose.read,treatments.read,stepcount.read,devices.read", fullHistory: fullHistory);

        (await ProfileActivationNamesAsync(conn, tenant)).Should().BeEmpty(
            "profile_activations has no governing scope, so no share sees it");
    }

    [Fact]
    public async Task ProfileActivations_AreIsolatedPerTenant()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        await SeedProfileActivationsAsync(tenant);
        await SeedProfileActivationsAsync(other);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty);
        (await ProfileActivationNamesAsync(conn, other)).Should().BeEmpty("one tenant never reads another's activations");
        (await ProfileActivationNamesAsync(conn, tenant)).Should().HaveCount(3);
    }

    [Fact]
    public async Task SensorStateReports_AreIsolatedPerTenant()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        await SeedSensorStateReportsAsync(tenant);
        await SeedSensorStateReportsAsync(other);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: false, visibleCategories: string.Empty);

        (await CountAsync(conn, "sensor_state_reports", other)).Should().Be(0, "one tenant never reads another's sensor state");
        (await CountAsync(conn, "sensor_state_reports", tenant)).Should().Be(2);
    }

    [Theory]
    [InlineData("devices.read", false, 1)]
    [InlineData("devices.read", true, 2)]
    [InlineData("glucose.read,treatments.read,stepcount.read", true, 0)]
    public async Task Share_SeesSensorStateReportsOnlyWithDevicesRead_ClampedTo24Hours(
        string visibleCategories, bool fullHistory, long expected)
    {
        var tenant = Guid.NewGuid();
        await SeedSensorStateReportsAsync(tenant);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await SetShareContextAsync(conn, tenant, isShare: true, visibleCategories: visibleCategories, fullHistory: fullHistory);

        (await CountAsync(conn, "sensor_state_reports", tenant)).Should().Be(expected);
    }

    private async Task SeedSensorStateReportsAsync(Guid tenantId)
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenantId, $"rls-{tenantId:N}", "rls-test");
        await conn.PinTenantAsync(tenantId);
        await ExecuteAsync(conn,
            "INSERT INTO sensor_state_reports (id, tenant_id, timestamp, state, reported_field, reported_value, data_source, device) VALUES " +
            "(gen_random_uuid(), @tid, now() - interval '5 minutes', 'WarmingUp', 'cgm.sensorState', 'WARM_UP', 'carelink-connector', 'CareLink MiniMed 780G'), " +
            "(gen_random_uuid(), @tid, now() - interval '3 days', 'Ok', 'cgm.sensorState', 'NO_ERROR_MESSAGE', 'carelink-connector', 'CareLink MiniMed 780G')",
            tenantId);
    }

    private async Task SeedProfileActivationsAsync(Guid tenantId)
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenantId, $"rls-{tenantId:N}", "rls-test");
        await conn.PinTenantAsync(tenantId);
        await ExecuteAsync(conn,
            "INSERT INTO profile_activations (id, tenant_id, start_timestamp, end_timestamp, phase, origin, base_profile_name, percentage, timeshift_ms, snapshot_is_customized) VALUES " +
            "(gen_random_uuid(), @tid, now() - interval '3 days', NULL, 'Requested', 'User', 'running-since-3-days', 100, 0, false), " +
            "(gen_random_uuid(), @tid, now() - interval '4 days', now() - interval '2 days', 'Requested', 'User', 'ended-2-days-ago', 100, 0, false), " +
            "(gen_random_uuid(), @tid, now() - interval '30 hours', now() - interval '1 hour', 'Effective', 'Connector', 'ended-1-hour-ago', 100, 0, false)",
            tenantId);
    }

    private static async Task<List<string>> ProfileActivationNamesAsync(NpgsqlConnection conn, Guid tenantId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT base_profile_name FROM profile_activations WHERE tenant_id = @tid";
        AddParam(cmd, "@tid", tenantId);
        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names;
    }

    private async Task SeedStateSpansAsync(Guid tenantId)
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenantId, $"rls-{tenantId:N}", "rls-test");
        await conn.PinTenantAsync(tenantId);
        await ExecuteAsync(conn,
            "INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, end_timestamp, created_at, updated_at) VALUES " +
            "(gen_random_uuid(), @tid, 'Profile', 'running-since-3-days', now() - interval '3 days', NULL, now(), now()), " +
            "(gen_random_uuid(), @tid, 'Profile', 'ended-2-days-ago', now() - interval '4 days', now() - interval '2 days', now(), now()), " +
            "(gen_random_uuid(), @tid, 'Override', 'ended-1-hour-ago', now() - interval '30 hours', now() - interval '1 hour', now(), now())",
            tenantId);
    }

    private async Task SeedMarkedPeriodsAsync(Guid tenantId)
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenantId);
        await ExecuteAsync(conn,
            "INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, end_timestamp, created_at, updated_at) VALUES " +
            "(gen_random_uuid(), @tid, 'DataExclusion', 'marked-running', now() - interval '3 days', NULL, now(), now()), " +
            "(gen_random_uuid(), @tid, 'DataExclusion', 'marked-ended-2-days-ago', now() - interval '4 days', now() - interval '2 days', now(), now()), " +
            "(gen_random_uuid(), @tid, 'DataExclusion', 'marked-ended-1-hour-ago', now() - interval '30 hours', now() - interval '1 hour', now(), now())",
            tenantId);
    }

    private static async Task<List<string>> StateSpanStatesAsync(NpgsqlConnection conn, Guid tenantId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT state FROM state_spans WHERE tenant_id = @tid";
        AddParam(cmd, "@tid", tenantId);
        var states = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            states.Add(reader.GetString(0));
        return states;
    }

    [Fact]
    public async Task EveryTenantScopedTable_HasCorrectRestrictiveSelectSharePolicy()
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT polrelid::regclass::text, polpermissive, polcmd, pg_get_expr(polqual, polrelid)
            FROM pg_policy WHERE polname = '{ShareRlsPolicy.PolicyName}'
            """;

        var policied = new Dictionary<string, (bool Permissive, char Cmd, string Using)>(StringComparer.Ordinal);
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                policied[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetChar(2), reader.GetString(3));
        }

        foreach (var table in _fx.TenantScopedTableNames)
        {
            policied.Should().ContainKey(table,
                $"the reconciler must apply '{ShareRlsPolicy.PolicyName}' to every tenant-scoped table");
            var (permissive, command, usingExpr) = policied[table];
            permissive.Should().BeFalse($"{table}'s share policy must be RESTRICTIVE");
            command.Should().Be('r', $"{table}'s share policy must be FOR SELECT");

            // Inspect the USING body so a wrong/missing scope can't pass as a present policy.
            usingExpr.Should().Contain("is_share", $"{table}'s policy must gate on app.is_share");
            var scope = ShareDataCategories.GoverningScopeFor(table);
            if (scope is null)
            {
                if (ShareDataCategories.SharedRowsFor(table) is { } shared)
                {
                    usingExpr.Should().Contain($"'{shared.Category}'", $"a share reads only those rows of {table}")
                        .And.Contain($"'{shared.Scope}'", $"{table}'s shared rows take {shared.Scope}");
                }
                else
                {
                    usingExpr.Should().NotContain("visible_categories",
                        $"{table} is hidden from shares, so its policy must not be unlockable by any category");
                }

                if (ShareDataCategories.SpanEndColumnFor(table) is { } end)
                {
                    usingExpr.Should().Contain("history_clamped",
                        $"{table} is hidden from shares but clamps a history-clamped member to 24 hours");
                    usingExpr.Should().Contain($"{end} IS NULL",
                        $"{table} is clamped by overlap, so a span still running stays visible");
                }
                else if (ShareDataCategories.RecencyColumnFor(table) is { } recency)
                {
                    usingExpr.Should().Contain("history_clamped",
                        $"{table} is hidden from shares but clamps a history-clamped member to 24 hours");
                    usingExpr.Should().Contain(recency, $"{table} is clamped by {recency}");
                    if (ShareDataCategories.RecencyIsUnixMillis(table))
                        usingExpr.Should().Contain("epoch", $"{table}'s {recency} holds Unix milliseconds");
                }
                else if (ShareDataCategories.ParentRecencyFor(table) is { } parent)
                {
                    usingExpr.Should().Contain("history_clamped",
                        $"{table} is hidden from shares but clamps a history-clamped member to 24 hours");
                    usingExpr.Should().Contain("EXISTS", $"{table} is clamped through its parent row");
                    usingExpr.Should().Contain(parent.Table, $"{table} is clamped by its {parent.Table} row's time");
                }
                else
                {
                    usingExpr.Should().NotContain("history_clamped",
                        $"{table} is hidden from shares and unclamped, so its policy must not carry the clamp");
                }
            }
            else
            {
                usingExpr.Should().Contain($"'{scope}'", $"{table} must gate on its governing scope {scope}");
                if (ShareDataCategories.SpanEndColumnFor(table) is { } end)
                {
                    usingExpr.Should().Contain("share_full_history",
                        $"{table} holds spans, so its policy must clamp shares without full history by overlap");
                    usingExpr.Should().Contain($"{end} IS NULL",
                        $"{table} is clamped by overlap, so a span still running stays visible");
                }
                else if (ShareDataCategories.RecencyColumnFor(table) is not null)
                {
                    usingExpr.Should().Contain("share_full_history",
                        $"{table} is time-series data, so its policy must clamp shares without full history to 24 hours");
                    usingExpr.Should().Contain("history_clamped",
                        $"{table} is time-series data, so its policy must clamp a history-clamped member to 24 hours");
                }
                else
                {
                    usingExpr.Should().NotContain("share_full_history",
                        $"{table} is deliberately unclamped (no per-row time), so its policy must not carry the clamp");
                    usingExpr.Should().NotContain("history_clamped",
                        $"{table} is deliberately unclamped (no per-row time), so its policy must not carry the clamp");
                }
            }
        }
    }

    [Fact]
    public async Task EveryTenantScopedTable_ReadsTheShareSettingsOncePerQuery()
    {
        await using var conn = await _fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(Guid.NewGuid());

        _fx.TenantScopedTableNames.Should().NotBeEmpty();
        foreach (var table in _fx.TenantScopedTableNames)
        {
            await using var read = new NpgsqlCommand($"SELECT * FROM {table}");
            var plan = await QueryPlans.ExplainAsync(conn, read);

            plan.Descendants("Subplan Name").Should().Contain(
                name => name.StartsWith("InitPlan"), $"{table}'s policy tests the settings before the scan: {plan}");
            plan.Descendants("Filter").Should().NotContain(
                filter => filter.Contains("app.is_share") || filter.Contains("app.visible_categories")
                    || filter.Contains("app.share_full_history") || filter.Contains("app.history_clamped"),
                $"a setting in a filter is read again for every row of {table}: {plan}");
        }
    }

    [Fact]
    public async Task Reconciler_IsIdempotent()
    {
        // Re-running the reconciler (every startup does) must not throw or change the policy set.
        var before = await CountSharePoliciesAsync();

        var act = () => DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync(
            _fx.MigratorConnectionString, NullLogger.Instance);
        await act.Should().NotThrowAsync();

        (await CountSharePoliciesAsync()).Should().Be(before, "DROP+CREATE must leave exactly one policy per table");
    }

    private async Task<long> CountSharePoliciesAsync()
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pg_policy WHERE polname = '{ShareRlsPolicy.PolicyName}'";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task SeedAsync(Guid tenantId)
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenantId, $"rls-{tenantId:N}", "rls-test");
        await conn.PinTenantAsync(tenantId);

        await ExecuteAsync(conn,
            $"INSERT INTO {GovernedTable} (id, tenant_id, timestamp, metric, source, sys_created_at, sys_updated_at) " +
            "VALUES (gen_random_uuid(), @tid, now(), 0, 0, now(), now())", tenantId);
        await ExecuteAsync(conn,
            $"INSERT INTO {HiddenTable} (id, tenant_id, user_id, name, config, created_at, sys_created_at, sys_updated_at) " +
            "VALUES (gen_random_uuid(), @tid, 'owner', 'face', '{}', now() - interval '30 days', now(), now())", tenantId);
        await ExecuteAsync(conn,
            $"INSERT INTO {TreatmentTable} (id, tenant_id, timestamp, insulin, automatic, bolus_kind, sys_created_at, sys_updated_at) " +
            "VALUES (gen_random_uuid(), @tid, now(), 1.0, false, 'Manual', now(), now())", tenantId);
    }

    private async Task SeedOldGovernedRowAsync(Guid tenantId)
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenantId);
        await ExecuteAsync(conn,
            $"INSERT INTO {GovernedTable} (id, tenant_id, timestamp, metric, source, sys_created_at, sys_updated_at) " +
            "VALUES (gen_random_uuid(), @tid, now() - interval '30 hours', 0, 0, now(), now())", tenantId);
    }

    private async Task SeedOldBolusAsync(Guid tenantId)
    {
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenantId);
        await ExecuteAsync(conn,
            $"INSERT INTO {TreatmentTable} (id, tenant_id, timestamp, insulin, automatic, bolus_kind, sys_created_at, sys_updated_at) " +
            "VALUES (gen_random_uuid(), @tid, now() - interval '30 hours', 1.0, false, 'Manual', now(), now())", tenantId);
    }

    private static Task ExecuteAsync(NpgsqlConnection conn, string sql, Guid tenantId) =>
        conn.ExecuteAsync(sql, ("tid", tenantId));

    /// <param name="historyClamped">The <c>app.history_clamped</c> value, or null to leave it unset.</param>
    private static async Task SetShareContextAsync(
        NpgsqlConnection conn, Guid tenantId, bool isShare, string visibleCategories, bool fullHistory = false,
        string? historyClamped = null)
    {
        await conn.PinTenantAsync(tenantId);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT set_config('app.is_share', @share, false), " +
            "set_config('app.visible_categories', @cats, false), " +
            "set_config('app.share_full_history', @full_history, false)" +
            (historyClamped is null ? "" : ", set_config('app.history_clamped', @history_clamped, false)");
        AddParam(cmd, "@share", isShare ? "true" : "false");
        AddParam(cmd, "@cats", visibleCategories);
        AddParam(cmd, "@full_history", fullHistory ? "true" : "false");
        if (historyClamped is not null)
            AddParam(cmd, "@history_clamped", historyClamped);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task<long> CountAsync(NpgsqlConnection conn, string table, Guid tenantId) =>
        conn.ScalarAsync<long>($"SELECT COUNT(*) FROM {table} WHERE tenant_id = @tid", ("tid", tenantId));

    private static void AddParam(NpgsqlCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
