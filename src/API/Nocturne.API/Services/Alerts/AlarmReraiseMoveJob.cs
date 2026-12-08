using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Moves the repeat interval of each of a tenant's alarm profiles into the glucose rules the profile
/// stood for, then removes the <c>reraise</c> key from every stored profile.
/// </summary>
/// <remarks>
/// A profile moves only when it is enabled, its <c>reraise</c> is enabled, and what it holds is a person's
/// choice (<see cref="IsPersonsChoice"/>): not the model's default, and not what the old settings dialog
/// wrote for the profile's type. Its interval becomes the <see cref="AlertRenotify"/> of each rule that
/// has none. A rule matches a profile when it reads a glucose value (a threshold, bucket, extreme or
/// count leaf, so a rule that only reads a rate of change or a forecast never matches),
/// <see cref="IRuleScopeClassifier"/> reads it as the profile's direction, and its severity is critical
/// exactly when the profile's type is urgent. Two profiles matching one rule give it the shorter interval
/// the engine accepts. Escalation is dropped with the setting.
/// <para>
/// The rules are written before the key is removed, and a rule that has a repeat is never written, so a run
/// that fails between the two repeats safely. A profile saved before this job runs has lost its key
/// and moves nothing.
/// </para>
/// </remarks>
/// <seealso cref="AlertRenotify"/>
internal sealed class AlarmReraiseMoveJob(ILogger<AlarmReraiseMoveJob> logger) : IScheduledJob
{
    internal const string JobName = "alarm-reraise-into-renotify";

    private const string ReraiseKey = "reraise";
    private const string RenotifyScope = "renotify";

    private static readonly Repeat ModelDefault = new(5, false);

    /// <summary>
    /// The repeat the old settings dialog wrote for a new profile of each glucose type
    /// (<c>getDefaultsForType</c> and <c>createDefaultAlarmProfile</c> of the web app's alarm profile types:
    /// urgent types 5 minutes with escalation on, High 15 minutes, Low 10 minutes). A profile still holding
    /// one never had its repeat chosen by a person.
    /// </summary>
    private static readonly IReadOnlyDictionary<AlarmTriggerType, Repeat> DialogPresets =
        new Dictionary<AlarmTriggerType, Repeat>
        {
            [AlarmTriggerType.UrgentLow] = new(5, true),
            [AlarmTriggerType.Low] = new(10, false),
            [AlarmTriggerType.High] = new(15, false),
            [AlarmTriggerType.UrgentHigh] = new(5, true),
        };

    private static readonly IReadOnlySet<AlertConditionType> GlucoseValueLeaves = new HashSet<AlertConditionType>
    {
        AlertConditionType.Threshold,
        AlertConditionType.GlucoseBucket,
        AlertConditionType.GlucoseExtreme,
        AlertConditionType.GlucoseCount,
    };

    private readonly record struct Target(RuleScopeClass Direction, bool Urgent);

    private readonly record struct Repeat(int IntervalMinutes, bool Escalate);

    /// <summary>
    /// Whether a profile's repeat is one a person set: it differs from the model's default and from the
    /// dialog's preset for <paramref name="type"/>. The interval and the escalation are compared as a pair,
    /// so a profile that differs only in escalation counts and moves its unchanged interval: escalation was
    /// a choice to repeat, and only the interval survives it.
    /// </summary>
    private static bool IsPersonsChoice(AlarmTriggerType type, Repeat repeat) =>
        repeat != ModelDefault && (!DialogPresets.TryGetValue(type, out var preset) || repeat != preset);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.Tenant!.TenantId;
        var contexts = run.Services.GetRequiredService<INocturneDbContextFactory>();

        string? stored;
        await using (var db = await contexts.CreateAsync(ct))
            stored = (await db.UISettings.AsNoTracking().FirstOrDefaultAsync(ct))?.AlarmConfiguration;
        if (stored is null)
            return JobOutcome.Done;

        var moved = await MoveAsync(run.Services, tenantId, IntervalsOf(stored), ct);
        if (moved > 0)
            logger.LogInformation("Moved alarm profile repeats into {Count} alert rule(s) of tenant {TenantId}", moved, tenantId);

        await RemoveKeyAsync(contexts, ct);
        return JobOutcome.Done;
    }

    private static Dictionary<Target, SortedSet<int>> IntervalsOf(string alarmConfiguration)
    {
        var intervals = new Dictionary<Target, SortedSet<int>>();
        if (JsonNode.Parse(alarmConfiguration) is not JsonObject { } root || root["profiles"] is not JsonArray profiles)
            return intervals;

        foreach (var profile in profiles.OfType<JsonObject>())
        {
            if (!Flag(profile["enabled"], true) || profile[ReraiseKey] is not JsonObject reraise || !Flag(reraise["enabled"], true))
                continue;

            var type = TypeOf(profile["alarmType"]);
            var repeat = new Repeat(Whole(reraise["intervalMinutes"]) ?? ModelDefault.IntervalMinutes, Flag(reraise["escalate"], false));
            if (!IsPersonsChoice(type, repeat) || TargetOf(type) is not { } target)
                continue;

            if (!intervals.TryGetValue(target, out var set))
                intervals[target] = set = [];
            set.Add(repeat.IntervalMinutes);
        }

        return intervals;
    }

    private static AlarmTriggerType TypeOf(JsonNode? alarmType) =>
        alarmType is JsonValue value && value.TryGetValue<string>(out var name)
            && Enum.TryParse<AlarmTriggerType>(name, ignoreCase: true, out var parsed)
                ? parsed
                : AlarmTriggerType.High;

    private static Target? TargetOf(AlarmTriggerType type) => type switch
    {
        AlarmTriggerType.UrgentLow => new Target(RuleScopeClass.Low, true),
        AlarmTriggerType.Low => new Target(RuleScopeClass.Low, false),
        AlarmTriggerType.High => new Target(RuleScopeClass.High, false),
        AlarmTriggerType.UrgentHigh => new Target(RuleScopeClass.High, true),
        _ => null,
    };

    private static bool Flag(JsonNode? node, bool whenMissing) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : whenMissing;

    private static int? Whole(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var whole) ? whole : null;

    private async Task<int> MoveAsync(
        IServiceProvider services, Guid tenantId, IReadOnlyDictionary<Target, SortedSet<int>> intervals, CancellationToken ct)
    {
        var classifier = services.GetRequiredService<IRuleScopeClassifier>();
        var validator = services.GetRequiredService<IAlertRuleConditionValidator>();
        var alerts = services.GetRequiredService<IAlertRepository>();
        var rules = services.GetRequiredService<IAlertRuleRepository>();

        var moved = 0;
        foreach (var snapshot in await alerts.GetRuleSnapshotsAsync(tenantId, ct))
        {
            if (snapshot.Renotify is not null || !ReadsGlucoseValue(snapshot))
                continue;

            var target = new Target(
                classifier.Classify(snapshot.ConditionType, snapshot.ConditionParams),
                snapshot.Severity == AlertRuleSeverity.Critical);
            if (!intervals.TryGetValue(target, out var candidates))
                continue;

            foreach (var interval in candidates)
            {
                var renotify = new AlertRenotify(interval);
                if (validator.Validate(
                        snapshot.ConditionType, snapshot.ConditionParams, snapshot.AutoResolveEnabled,
                        snapshot.AutoResolveParams, snapshot.ClientConfiguration, renotify)
                    .Any(i => i.Scope == RenotifyScope))
                    continue;

                if (await rules.SetRenotifyIfNoneAsync(snapshot.Id, renotify, ct))
                    moved++;
                break;
            }
        }

        return moved;
    }

    private bool ReadsGlucoseValue(AlertRuleSnapshot rule)
    {
        try
        {
            return RuleTrees.Leaves(rule.ConditionType, rule.ConditionParams)
                .Any(leaf => leaf.Kind is { } kind && GlucoseValueLeaves.Contains(kind));
        }
        catch (RustAlertEngineException ex)
        {
            logger.LogWarning(ex, "Alert rule {RuleId} cannot be read, so no alarm profile repeat moves into it", rule.Id);
            return false;
        }
    }

    private static async Task RemoveKeyAsync(INocturneDbContextFactory contexts, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                var row = await UISettingsService.LockedRowAsync(db, token);
                if (row.AlarmConfiguration is null
                    || JsonNode.Parse(row.AlarmConfiguration) is not JsonObject { } root
                    || root["profiles"] is not JsonArray profiles)
                    return;

                if (profiles.OfType<JsonObject>().Count(p => p.Remove(ReraiseKey)) == 0)
                    return;
                row.AlarmConfiguration = root.ToJsonString();
                await db.SaveChangesAsync(token);
            },
            ct: ct);
    }
}
