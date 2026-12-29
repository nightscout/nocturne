using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The one-time move of each alarm profile's stored repeat into the tenant's rules, on PostgreSQL
/// under the runtime role, which holds the alarm configuration column and the rules it writes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AlarmReraiseMoveJobTests(AlarmReraiseMoveJobTests.Database database)
    : IClassFixture<AlarmReraiseMoveJobTests.Database>
{
    public sealed class Database() : MigratedDatabase("alarm_reraise_move");

    private const string Below = """{"schema_version":2,"operator":"<","value":70}""";
    private const string Above = """{"schema_version":2,"operator":">","value":180}""";
    private const string NoSignal = """{"schema_version":2,"timeout_minutes":20}""";
    private const string FallingFast = """{"schema_version":2,"operator":"<=","value":-3}""";
    private const string RateUnderSustained = """{"schema_version":2,"minutes":15,"child":{"type":"rate_of_change","rate_of_change":{"operator":"<=","value":-3}}}""";
    private const string ForecastUnderSustained = """{"schema_version":2,"minutes":10,"child":{"type":"predicted","predicted":{"operator":"<=","value":55,"within_minutes":20}}}""";
    private const string ThresholdAndRate = """{"schema_version":2,"operator":"and","conditions":[{"type":"threshold","threshold":{"operator":"<","value":70}},{"type":"rate_of_change","rate_of_change":{"operator":"<=","value":-3}}]}""";
    private const string ThresholdUnderSustained = """{"schema_version":2,"minutes":5,"child":{"type":"threshold","threshold":{"operator":"<","value":70}}}""";

    private const string BelowOrNoSignal = """{"schema_version":2,"operator":"or","conditions":[{"type":"threshold","threshold":{"operator":"<","value":70}},{"type":"signal_loss","signal_loss":{"timeout_minutes":20}}]}""";
    private const string BelowOrAbove = """{"schema_version":2,"operator":"or","conditions":[{"type":"threshold","threshold":{"operator":"<","value":70}},{"type":"threshold","threshold":{"operator":">","value":180}}]}""";

    private sealed record Seeded(Guid Tenant, AlertRepository Alerts, AlertRuleRepository Rules, SuppliedContextFactory Contexts);

    private async Task<Seeded> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"reraise-{tenant:N}", "alarm-reraise-move");
        }

        var contexts = new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant));
        return new Seeded(tenant, new AlertRepository(contexts), new AlertRuleRepository(contexts, TimeProvider.System), contexts);
    }

    private static Task<Guid> RuleAsync(
        Seeded t, string name, string body, AlertRuleSeverity severity,
        AlertConditionType type = AlertConditionType.Threshold, AlertRenotify? renotify = null) =>
        t.Rules.CreateAsync(
            new NewAlertRule(
                new AlertRuleWrite(name, null, type, body, RuleScopeClass.Undirected, severity, true, 0, false, false,
                    null, "{}", Renotify: renotify),
                []),
            CancellationToken.None);

    private static JsonObject Profile(
        string alarmType, bool reraiseEnabled = true, int interval = 5, bool escalate = false, bool enabled = true) =>
        new()
        {
            ["id"] = Guid.NewGuid().ToString(),
            ["name"] = $"{alarmType} profile",
            ["enabled"] = enabled,
            ["alarmType"] = alarmType,
            ["threshold"] = 70,
            ["reraise"] = new JsonObject
            {
                ["enabled"] = reraiseEnabled,
                ["intervalMinutes"] = interval,
                ["escalate"] = escalate,
                ["escalationVolumeStep"] = 20,
            },
        };

    private async Task StoreAsync(Seeded t, params JsonObject[] profiles)
    {
        await using var db = await t.Contexts.CreateAsync(CancellationToken.None);
        db.UISettings.Add(new UISettingsEntity
        {
            TenantId = t.Tenant,
            AlarmConfiguration = new JsonObject { ["version"] = 1, ["profiles"] = new JsonArray(profiles) }.ToJsonString(),
        });
        await db.SaveChangesAsync();
    }

    private async Task<JsonArray> StoredProfilesAsync(Seeded t)
    {
        await using var db = await t.Contexts.CreateAsync(CancellationToken.None);
        var row = await db.UISettings.AsNoTracking().SingleAsync();
        return JsonNode.Parse(row.AlarmConfiguration!)!["profiles"]!.AsArray();
    }

    private async Task<Dictionary<string, int?>> RenotifiesAsync(Seeded t) =>
        (await t.Alerts.GetRulesAsync(CancellationToken.None))
        .ToDictionary(r => r.Rule.Name, r => r.Rule.Renotify?.IntervalMinutes);

    private static async Task<JobOutcome> RunAsync(Seeded t)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<INocturneDbContextFactory>(t.Contexts)
            .AddSingleton<IRuleScopeClassifier>(new RuleScopeClassifier(NullLogger<RuleScopeClassifier>.Instance))
            .AddSingleton<IAlertRuleConditionValidator>(new AlertRuleConditionValidator())
            .AddSingleton<IAlertRepository>(t.Alerts)
            .AddSingleton<IAlertRuleRepository>(t.Rules)
            .BuildServiceProvider();
        return await new AlarmReraiseMoveJob(NullLogger<AlarmReraiseMoveJob>.Instance).RunAsync(
            new JobRun(new TenantContext(t.Tenant, "t", "T", true, IsDemo: false), null, 0, services, DateTimeOffset.UnixEpoch),
            CancellationToken.None);
    }

    [Fact]
    public async Task A_profile_at_the_old_default_moves_nothing()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow"));

        (await RunAsync(t)).Should().Be(JobOutcome.Done);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = null });
    }

    /// <summary>No mute of lows silences the mixed rule, but it is the low the profile repeated.</summary>
    [Theory]
    [InlineData(BelowOrNoSignal, 12)]
    [InlineData(BelowOrAbove, null)]
    public async Task A_low_profile_moves_into_a_rule_that_alerts_on_a_low_and_no_high(string body, int? expected)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Mixed", body, AlertRuleSeverity.Warning, AlertConditionType.Composite);
        await StoreAsync(t, Profile("Low", interval: 12));

        (await RunAsync(t)).Should().Be(JobOutcome.Done);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Mixed"] = expected });
    }

    [Fact]
    public async Task A_profile_with_another_interval_moves_into_the_rules_of_its_direction_and_urgency_only()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await RuleAsync(t, "Low", Below, AlertRuleSeverity.Warning);
        await RuleAsync(t, "Urgent high", Above, AlertRuleSeverity.Critical);
        await RuleAsync(t, "High", Above, AlertRuleSeverity.Warning);
        await RuleAsync(t, "Other", NoSignal, AlertRuleSeverity.Critical, AlertConditionType.SignalLoss);
        await StoreAsync(t, Profile("UrgentLow", interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?>
        {
            ["Urgent low"] = 12,
            ["Low"] = null,
            ["Urgent high"] = null,
            ["High"] = null,
            ["Other"] = null,
        });
    }

    [Theory]
    [InlineData("Low", "Low", 25)]
    [InlineData("High", "High", 20)]
    [InlineData("UrgentHigh", "Urgent high", 7)]
    public async Task Each_glucose_profile_type_moves_into_its_own_rules(string alarmType, string ruleName, int interval)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await RuleAsync(t, "Low", Below, AlertRuleSeverity.Warning);
        await RuleAsync(t, "Urgent high", Above, AlertRuleSeverity.Critical);
        await RuleAsync(t, "High", Above, AlertRuleSeverity.Warning);
        await StoreAsync(t, Profile(alarmType, interval: interval));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Where(r => r.Value is not null).Should()
            .Equal(new Dictionary<string, int?> { [ruleName] = interval });
    }

    [Fact]
    public async Task An_info_rule_counts_as_not_urgent()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Info low", Below, AlertRuleSeverity.Info);
        await StoreAsync(t, Profile("Low", interval: 25), Profile("UrgentLow", interval: 3));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Info low"] = 25 });
    }

    [Theory]
    [InlineData("UrgentLow", 5, true)]
    [InlineData("Low", 10, false)]
    [InlineData("High", 15, false)]
    [InlineData("UrgentHigh", 5, true)]
    [InlineData("UrgentLow", 15, false)]
    [InlineData("UrgentHigh", 10, false)]
    [InlineData("Low", 15, false)]
    [InlineData("High", 10, false)]
    [InlineData("High", 5, true)]
    public async Task A_profile_holding_a_repeat_the_old_dialog_wrote_moves_nothing_whatever_its_type(
        string alarmType, int interval, bool escalate)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await RuleAsync(t, "Low", Below, AlertRuleSeverity.Warning);
        await RuleAsync(t, "High", Above, AlertRuleSeverity.Warning);
        await RuleAsync(t, "Urgent high", Above, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile(alarmType, interval: interval, escalate: escalate));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Values.Should().OnlyContain(v => v == null);
    }

    [Theory]
    [InlineData("Low", 10, true, "Low")]
    [InlineData("Low", 20, false, "Low")]
    [InlineData("High", 30, false, "High")]
    [InlineData("UrgentHigh", 15, true, "Urgent high")]
    public async Task A_repeat_the_old_dialog_never_wrote_is_a_choice(
        string alarmType, int interval, bool escalate, string ruleName)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Low", Below, AlertRuleSeverity.Warning);
        await RuleAsync(t, "High", Above, AlertRuleSeverity.Warning);
        await RuleAsync(t, "Urgent high", Above, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile(alarmType, interval: interval, escalate: escalate));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Where(r => r.Value is not null).Should()
            .Equal(new Dictionary<string, int?> { [ruleName] = interval });
    }

    [Fact]
    public async Task A_profile_that_differs_from_a_dialog_repeat_only_in_escalation_moves_its_interval_without_steps()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "High", Above, AlertRuleSeverity.Warning);
        await StoreAsync(t, Profile("High", interval: 15, escalate: true));

        await RunAsync(t);

        var rule = (await t.Alerts.GetRulesAsync(CancellationToken.None)).Single().Rule;
        rule.Renotify!.IntervalMinutes.Should().Be(15);
        rule.Renotify.Steps.Should().BeEmpty();
    }

    [Fact]
    public async Task An_urgent_profile_with_escalation_turned_off_is_back_at_the_model_default_and_moves_nothing()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", interval: 5, escalate: false));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Values.Should().OnlyContain(v => v == null);
    }

    [Fact]
    public async Task A_rule_that_has_a_repeat_keeps_it()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Has repeat", Below, AlertRuleSeverity.Critical, renotify: new AlertRenotify(30));
        await RuleAsync(t, "No repeat", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(
            new Dictionary<string, int?> { ["Has repeat"] = 30, ["No repeat"] = 12 });
    }

    [Fact]
    public async Task A_profile_with_its_repeat_off_moves_nothing()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", reraiseEnabled: false, interval: 10, escalate: true));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = null });
    }

    [Fact]
    public async Task A_disabled_profile_moves_nothing()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", interval: 12, enabled: false));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = null });
    }

    [Theory]
    [InlineData("RisingFast")]
    [InlineData("FallingFast")]
    [InlineData("StaleData")]
    [InlineData("ForecastLow")]
    [InlineData("Custom")]
    public async Task A_profile_type_with_no_glucose_rule_moves_nowhere(string alarmType)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await RuleAsync(t, "Low", Below, AlertRuleSeverity.Warning);
        await RuleAsync(t, "High", Above, AlertRuleSeverity.Warning);
        await RuleAsync(t, "Urgent high", Above, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile(alarmType, interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Values.Should().OnlyContain(v => v == null);
    }

    [Theory]
    [InlineData(AlertConditionType.RateOfChange, FallingFast)]
    [InlineData(AlertConditionType.Sustained, RateUnderSustained)]
    [InlineData(AlertConditionType.Sustained, ForecastUnderSustained)]
    public async Task A_rule_that_reads_only_a_rate_or_a_forecast_is_not_a_glucose_rule(
        AlertConditionType type, string body)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Rate or forecast", body, AlertRuleSeverity.Warning, type);
        await RuleAsync(t, "Critical rate or forecast", body, AlertRuleSeverity.Critical, type);
        await StoreAsync(t, Profile("Low", interval: 12), Profile("UrgentLow", interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Values.Should().OnlyContain(v => v == null);
    }

    [Fact]
    public async Task A_rule_that_reads_a_glucose_value_among_other_leaves_is_a_glucose_rule()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Low and falling", ThresholdAndRate, AlertRuleSeverity.Warning, AlertConditionType.Composite);
        await StoreAsync(t, Profile("Low", interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Low and falling"] = 12 });
    }

    [Fact]
    public async Task A_threshold_under_a_sustained_root_is_a_glucose_rule()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Sustained low", ThresholdUnderSustained, AlertRuleSeverity.Warning, AlertConditionType.Sustained);
        await StoreAsync(t, Profile("Low", interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Sustained low"] = 12 });
    }

    [Theory]
    [InlineData(20, 12)]
    [InlineData(12, 20)]
    public async Task Two_profiles_matching_one_rule_give_it_the_shorter_interval(int first, int second)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Low", Below, AlertRuleSeverity.Warning);
        await StoreAsync(t, Profile("Low", interval: first), Profile("Low", interval: second));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Low"] = 12 });
    }

    [Fact]
    public async Task A_second_run_changes_nothing_and_leaves_a_repeat_edited_since()
    {
        var t = await SeedTenantAsync();
        var rule = await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", interval: 12));
        await RunAsync(t);
        var moved = await t.Alerts.GetRuleAsync(rule, CancellationToken.None);
        var stored = await StoredProfilesAsync(t);
        await t.Rules.UpdateAsync(rule, AlertRuleWrite.Of(moved!) with { Renotify = new AlertRenotify(45) }, CancellationToken.None);

        (await RunAsync(t)).Should().Be(JobOutcome.Done);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = 45 });
        (await StoredProfilesAsync(t)).ToJsonString().Should().Be(stored.ToJsonString());
    }

    [Fact]
    public async Task A_profile_type_stored_in_another_case_still_moves()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("urgentlow", interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = 12 });
    }

    [Fact]
    public async Task A_profile_with_no_type_is_a_high_profile()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "High", Above, AlertRuleSeverity.Warning);
        var profile = Profile("High", interval: 12);
        profile.Remove("alarmType");
        await StoreAsync(t, profile);

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["High"] = 12 });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1441)]
    public async Task An_interval_the_engine_would_refuse_moves_nowhere(int interval)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", interval: interval));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = null });
    }

    [Fact]
    public async Task An_interval_the_engine_refuses_does_not_stop_a_longer_one_that_it_accepts()
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", interval: 0), Profile("UrgentLow", interval: 12));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = 12 });
    }

    [Fact]
    public async Task A_repeat_stored_since_the_rules_were_read_is_not_replaced()
    {
        var t = await SeedTenantAsync();
        var rule = await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await t.Rules.SetRenotifyIfNoneAsync(rule, new AlertRenotify(30), CancellationToken.None);

        (await t.Rules.SetRenotifyIfNoneAsync(rule, new AlertRenotify(10), CancellationToken.None)).Should().BeFalse();

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = 30 });
    }

    [Fact]
    public async Task Setting_a_repeat_on_a_unit_is_refused_because_the_lock_would_end_before_the_save()
    {
        var t = await SeedTenantAsync();
        var rule = await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await using var unit = await DbUnitOfWork.OpenAsync(t.Contexts);

        var set = () => new AlertRuleRepository(unit, TimeProvider.System)
            .SetRenotifyIfNoneAsync(rule, new AlertRenotify(30), CancellationToken.None);

        await set.Should().ThrowAsync<InvalidOperationException>();
        (await RenotifiesAsync(t)).Values.Should().OnlyContain(v => v == null);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1440)]
    public async Task An_interval_at_the_engines_limits_moves(int interval)
    {
        var t = await SeedTenantAsync();
        await RuleAsync(t, "Urgent low", Below, AlertRuleSeverity.Critical);
        await StoreAsync(t, Profile("UrgentLow", interval: interval));

        await RunAsync(t);

        (await RenotifiesAsync(t)).Should().Equal(new Dictionary<string, int?> { ["Urgent low"] = interval });
    }

    [Fact]
    public async Task The_reraise_key_is_removed_from_every_profile_and_the_rest_is_kept()
    {
        var t = await SeedTenantAsync();
        var kept = Profile("Low", interval: 12);
        await StoreAsync(t, kept, Profile("RisingFast"), Profile("High", reraiseEnabled: false));

        await RunAsync(t);

        var profiles = await StoredProfilesAsync(t);
        profiles.Should().HaveCount(3);
        profiles.OfType<JsonObject>().Should().OnlyContain(p => !p.ContainsKey("reraise"));
        profiles[0]!["id"]!.GetValue<string>().Should().Be(kept["id"]!.GetValue<string>());
        profiles[0]!["threshold"]!.GetValue<int>().Should().Be(70);
    }

    [Fact]
    public async Task A_tenant_with_no_settings_row_is_done_and_gets_none()
    {
        var t = await SeedTenantAsync();

        (await RunAsync(t)).Should().Be(JobOutcome.Done);

        await using var db = await t.Contexts.CreateAsync(CancellationToken.None);
        (await db.UISettings.AsNoTracking().AnyAsync()).Should().BeFalse();
    }
}
