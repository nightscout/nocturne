using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A managed write's stand-ins and review reasons (<see cref="AlertRuleManagedFields.StandInFor"/>,
/// <see cref="AlertRuleManagedFields.ReasonFor"/>) are judged against the value stored when the write
/// lands, on PostgreSQL, where a value no member has can be stored.
/// </summary>
[Trait("Category", "Integration")]
public class AlertRuleRepositoryStandInPostgresTests(AlertRuleRepositoryStandInPostgresTests.Database database)
    : IClassFixture<AlertRuleRepositoryStandInPostgresTests.Database>
{
    private const AlertRuleUnreadableValues Severity = AlertRuleUnreadableValues.Severity;
    private const AlertRuleUnreadableValues ConditionType = AlertRuleUnreadableValues.ConditionType;

    public sealed class Database() : MigratedDatabase("alert_rule_stand_ins");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private AlertRuleRepository Repository(Guid tenant) =>
        new(new SuppliedContextFactory(() => Context(tenant)), TimeProvider.System);

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"stand-ins-{tenant:N}", "alert-rule-stand-ins");
        return tenant;
    }

    /// <summary>A rule whose columns are then set as given, in their stored text.</summary>
    private async Task<Guid> RuleAsync(Guid tenant, string set)
    {
        var id = await Repository(tenant).CreateAsync(
            new NewAlertRule(
                new AlertRuleWrite(
                    "Low", null, AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
                    RuleScopeClass.Low, AlertRuleSeverity.Warning, IsEnabled: true, SortOrder: 0,
                    AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null, ClientConfiguration: "{}"),
                []),
            CancellationToken.None);
        await using var db = Context(tenant);
        await db.Database.ExecuteSqlRawAsync($"UPDATE alert_rules SET {set} WHERE id = {{0}}", id);
        return id;
    }

    private async Task<string> StoredAsync(Guid tenant, Guid rule)
    {
        await using var db = Context(tenant);
        return await db.Database
            .SqlQuery<string>($"SELECT condition_type || ',' || severity || ',' || coalesce(review_reason, 'none') AS \"Value\" FROM alert_rules WHERE id = {rule}")
            .SingleAsync();
    }

    [Theory]
    [InlineData("severity = 'normal'", Severity, Severity, "threshold,critical,severity_unrecognized")]
    [InlineData("condition_type = 'threshold_low'", ConditionType, ConditionType, "composite,warning,condition_type_unrecognized")]
    [InlineData("severity = 'normal'", Severity, AlertRuleUnreadableValues.None, "threshold,normal,severity_unrecognized")]
    [InlineData("severity = 'normal', review_reason = 'legacy_condition_converted'", Severity, Severity, "threshold,critical,legacy_condition_converted")]
    [InlineData("severity = 'normal', condition_type = 'threshold_low'", Severity | ConditionType, Severity | ConditionType, "composite,critical,condition_type_unrecognized")]
    [InlineData("severity = 'info'", Severity, Severity, "threshold,info,none")]
    [InlineData("condition_type = 'threshold'", ConditionType, ConditionType, "threshold,warning,none")]
    [InlineData("severity = 'normal'", AlertRuleUnreadableValues.None, AlertRuleUnreadableValues.None, "threshold,normal,none")]
    public async Task A_stand_in_and_its_reason_are_stored_only_for_a_column_that_still_holds_a_value_no_member_has(
        string stored, AlertRuleUnreadableValues reasonFor, AlertRuleUnreadableValues standInFor, string expected)
    {
        var tenant = await TenantAsync();
        var rule = await RuleAsync(tenant, stored);
        var other = await RuleAsync(tenant, "severity = 'normal', condition_type = 'threshold_low'");

        (await Repository(tenant).SetManagedFieldsAsync(
            rule, new AlertRuleManagedFields(ReasonFor: reasonFor, StandInFor: standInFor), CancellationToken.None))
            .Should().BeTrue();

        (await StoredAsync(tenant, rule)).Should().Be(expected);
        (await StoredAsync(tenant, other)).Should().Be("threshold_low,normal,none", "the write touches only its own rule");
    }
}
