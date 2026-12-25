using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>WaitForDeliveryInRulesThroughDnd</c> on a real PostgreSQL as the migrator over the rules of two tenants,
/// then runs it again.
/// </summary>
public class WaitForDeliveryInRulesThroughDndFixture : IAsyncLifetime
{
    private const string Migration = "20261224204251_WaitForDeliveryInRulesThroughDnd";
    private const string Previous = "20261224080000_StopMappingDiscrepancyTables";

    private static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111116612");
    private static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222226612");

    private const string Low = """{"type":"threshold","threshold":{"operator":"<","value":70}}""";

    private const string NotFiring =
        """{"type":"not","not":{"child":{"type":"alert_state","alert_state":{"alert_id":"00000000-0000-0000-0000-000000000001","state":"firing"}}}}""";

    private static string State(string state, string extra = "") =>
        $$$"""{"type":"alert_state","_uid":"u1","alert_state":{"alert_id":"00000000-0000-0000-0000-000000000001","state":"{{{state}}}"{{{extra}}}}}""";

    private static string Not(string child) => $$$"""{"type":"not","not":{"child":{{{child}}}}}""";

    private static string Sustained(string child) => $$$"""{"type":"sustained","sustained":{"minutes":5,"child":{{{child}}}}}""";

    private static string All(string op, params string[] children) =>
        $$$"""{"type":"composite","composite":{"operator":"{{{op}}}","conditions":[{{{string.Join(',', children)}}}]}}""";

    private static readonly Dictionary<string, Seed> Seeds = new[]
    {
        new Seed("Unless", All("and", Low, Not(State("firing"))), All("and", Low, Not(State("delivered")))),
        new Seed("UnlessInB", All("and", Low, Not(State("firing"))), All("and", Low, Not(State("delivered"))), InB: true),
        new Seed("Disabled", Not(State("firing")), Not(State("delivered")), Enabled: false),
        new Seed("ForMinutes", Not(State("firing", ",\"for_minutes\":15")), Not(State("delivered", ",\"for_minutes\":15"))),
        new Seed("Nested",
            All("or", Low, Sustained(Not(All("or", State("firing"), Low, Sustained(State("firing")))))),
            All("or", Low, Sustained(Not(All("or", State("delivered"), Low, Sustained(State("delivered"))))))),
        new Seed("OnlyTheWaitOfAnEscalation",
            All("and", State("firing"), Not(State("firing"))), All("and", State("firing"), Not(State("delivered")))),

        new Seed("ResolvedByTheOtherAlert", Not(State("firing")), Not(State("delivered")),
            AutoResolve: All("or", Low, State("firing"), Not(State("firing")), Not(Not(State("firing")))),
            ExpectedAutoResolve: All("or", Low, State("delivered"), Not(State("firing")), Not(Not(State("delivered"))))),
        new Seed("ResolvedByTheOtherAlertAlone", Not(State("firing")), Not(State("delivered")),
            AutoResolve: State("firing"), ExpectedAutoResolve: State("delivered")),
        new Seed("NoAutoResolve", Not(State("firing")), Not(State("delivered")), AutoResolve: null),
        new Seed("JsonNullAutoResolve", Not(State("firing")), Not(State("delivered")), AutoResolve: "null"),

        new Seed("ResolvesButDoesNotWait", All("and", Low), AutoResolve: State("firing")),
        new Seed("Escalation", All("and", Low, State("firing", ",\"for_minutes\":15"))),
        new Seed("DoubleNot", Not(Not(State("firing")))),
        new Seed("OtherStates", Not(All("or", State("unacknowledged"), State("acknowledged")))),
        new Seed("WarningThroughDnd", Not(State("firing")), Not(State("delivered")), Severity: "warning", ThroughDnd: true),
        new Seed("Warning", Not(State("firing")), Severity: "warning"),
        new Seed("Info", Not(State("firing")), Severity: "info"),
        new Seed("Malformed", """{"type":"composite","composite":{"operator":"and","conditions":[null,3,{"type":null},{"type":"not"}]}}"""),
    }.ToDictionary(seed => seed.Name);

    internal static IEnumerable<string> Names => Seeds.Keys;

    private Dictionary<string, Row> Before { get; } = [];
    private Dictionary<string, Row> AfterUp { get; } = [];
    private Dictionary<string, Row> AfterSecondUp { get; } = [];
    private string _migrator = string.Empty;

    /// <param name="Tree">The body as a full node.</param>
    /// <param name="Expected">The body after the migration; null when it is not to change.</param>
    /// <param name="ExpectedAutoResolve">As <paramref name="Expected"/>, for <paramref name="AutoResolve"/>.</param>
    private sealed record Seed(
        string Name, string Tree, string? Expected = null, string Severity = "critical", bool Enabled = true, bool InB = false, bool ThroughDnd = false,
        string? AutoResolve = NotFiring, string? ExpectedAutoResolve = null)
    {
        public Guid Id { get; } = Guid.CreateVersion7();

        public Guid Tenant => InB ? TenantB : TenantA;

        public string Kind => (string)JsonNode.Parse(Tree)!["type"]!;

        public static JsonNode Body(string tree)
        {
            var node = JsonNode.Parse(tree)!;
            var body = node[(string)node["type"]!]!.DeepClone();
            body["schema_version"] = 2;
            return body;
        }
    }

    /// <summary>A stored rule, its two trees apart from every other column.</summary>
    private sealed record Row(string Body, string? AutoResolve, string Rest);

    internal void ShouldHold(string name)
    {
        var expected = Seed.Body(Seeds[name].Expected ?? Seeds[name].Tree);
        JsonNode.DeepEquals(JsonNode.Parse(AfterUp[name].Body), expected).Should().BeTrue(AfterUp[name].Body);
        var resolve = Seeds[name].ExpectedAutoResolve ?? Seeds[name].AutoResolve;
        (AfterUp[name].AutoResolve is null).Should().Be(resolve is null);
        if (resolve is not null)
            JsonNode.DeepEquals(JsonNode.Parse(AfterUp[name].AutoResolve!), JsonNode.Parse(resolve)).Should().BeTrue(AfterUp[name].AutoResolve);
        AfterUp[name].Rest.Should().Be(Before[name].Rest);
        AfterSecondUp[name].Should().Be(AfterUp[name]);
    }

    public async Task InitializeAsync()
    {
        _migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(Previous, "wait_for_delivery")).MigratorConnectionString;
        await SeedAsync();
        await ReadAsync(Before);
        await MigrateToAsync(Migration);
        await ReadAsync(AfterUp);
        await MigrateToAsync(Previous);
        await MigrateToAsync(Migration);
        await ReadAsync(AfterSecondUp);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a-6612", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b-6612", "Tenant B");

        foreach (var seed in Seeds.Values)
        {
            await conn.PinTenantAsync(seed.Tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alert_rules
                  (id, tenant_id, name, condition_type, condition_params, auto_resolve_enabled, auto_resolve_params,
                   severity, client_configuration, is_enabled, allow_through_dnd, scope_class, sort_order, created_at, updated_at)
                VALUES (@id, @tenant, @name, @kind, @body::jsonb, true, @autoResolve::jsonb, @severity, '{}'::jsonb, @enabled, @throughDnd,
                        'low', 0, '2026-10-04', '2026-10-04');
                """;
            cmd.Parameters.AddWithValue("id", seed.Id);
            cmd.Parameters.AddWithValue("tenant", seed.Tenant);
            cmd.Parameters.AddWithValue("name", seed.Name);
            cmd.Parameters.AddWithValue("kind", seed.Kind);
            cmd.Parameters.AddWithValue("body", Seed.Body(seed.Tree).ToJsonString());
            cmd.Parameters.AddWithValue("autoResolve", (object?)seed.AutoResolve ?? DBNull.Value);
            cmd.Parameters.AddWithValue("severity", seed.Severity);
            cmd.Parameters.AddWithValue("throughDnd", seed.ThroughDnd);
            cmd.Parameters.AddWithValue("enabled", seed.Enabled);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private async Task ReadAsync(Dictionary<string, Row> rows)
    {
        await using var conn = new NpgsqlConnection(_migrator);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, condition_params::text, auto_resolve_params::text, (to_jsonb(r) - 'condition_params' - 'auto_resolve_params')::text FROM alert_rules r;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[reader.GetString(0)] = new Row(
                    reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3));
        }
    }
}

/// <inheritdoc cref="WaitForDeliveryInRulesThroughDndFixture"/>
[Trait("Category", "Integration")]
public class WaitForDeliveryInRulesThroughDndTests(WaitForDeliveryInRulesThroughDndFixture fixture)
    : IClassFixture<WaitForDeliveryInRulesThroughDndFixture>
{
    public static TheoryData<string> Rules => [.. WaitForDeliveryInRulesThroughDndFixture.Names];

    [Theory]
    [MemberData(nameof(Rules))]
    public void Only_what_a_rule_that_alerts_through_do_not_disturb_waits_on_becomes_delivered_and_a_second_run_changes_nothing(string rule) =>
        fixture.ShouldHold(rule);
}
