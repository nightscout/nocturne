using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Profiles;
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
/// Only a profile that is enabled, with <c>reraise</c> enabled and not at its old default (an interval
/// other than 5 minutes, or escalation on), moves: its interval becomes the <see cref="AlertRenotify"/>
/// of each rule that has none. A rule matches a profile when <see cref="IRuleScopeClassifier"/> reads it as
/// the profile's direction and its severity is critical exactly when the profile's type is urgent;
/// rules that read a rate of change or a forecast are left to the profile types that have no rule.
/// Two profiles matching one rule give it the shorter interval. Escalation is dropped with the setting.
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
    private const int DefaultIntervalMinutes = 5;

    private readonly record struct Target(RuleScopeClass Direction, bool Urgent);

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

    private static Dictionary<Target, int> IntervalsOf(string alarmConfiguration)
    {
        var intervals = new Dictionary<Target, int>();
        if (JsonNode.Parse(alarmConfiguration) is not JsonObject { } root || root["profiles"] is not JsonArray profiles)
            return intervals;

        foreach (var profile in profiles.OfType<JsonObject>())
        {
            if (!Flag(profile["enabled"], true) || profile[ReraiseKey] is not JsonObject reraise || !Flag(reraise["enabled"], true))
                continue;

            var interval = Whole(reraise["intervalMinutes"]) ?? DefaultIntervalMinutes;
            if (interval == DefaultIntervalMinutes && !Flag(reraise["escalate"], false))
                continue;
            if (interval is < 1 or > AlertRenotify.MaxIntervalMinutes || TargetOf(profile["alarmType"]) is not { } target)
                continue;

            intervals[target] = intervals.TryGetValue(target, out var shorter) ? Math.Min(shorter, interval) : interval;
        }

        return intervals;
    }

    private static Target? TargetOf(JsonNode? alarmType)
    {
        var type = alarmType is JsonValue value && value.TryGetValue<string>(out var name)
            && Enum.TryParse<AlarmTriggerType>(name, ignoreCase: true, out var parsed)
                ? parsed
                : AlarmTriggerType.High;
        return type switch
        {
            AlarmTriggerType.UrgentLow => new Target(RuleScopeClass.Low, true),
            AlarmTriggerType.Low => new Target(RuleScopeClass.Low, false),
            AlarmTriggerType.High => new Target(RuleScopeClass.High, false),
            AlarmTriggerType.UrgentHigh => new Target(RuleScopeClass.High, true),
            _ => null,
        };
    }

    private static bool Flag(JsonNode? node, bool whenMissing) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : whenMissing;

    private static int? Whole(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var whole) ? whole : null;

    private static async Task<int> MoveAsync(
        IServiceProvider services, Guid tenantId, IReadOnlyDictionary<Target, int> intervals, CancellationToken ct)
    {
        var classifier = services.GetRequiredService<IRuleScopeClassifier>();
        var alerts = services.GetRequiredService<IAlertRepository>();
        var rules = services.GetRequiredService<IAlertRuleRepository>();

        var moved = 0;
        foreach (var snapshot in await alerts.GetRuleSnapshotsAsync(tenantId, ct))
        {
            if (snapshot.Renotify is not null
                || snapshot.ConditionType is AlertConditionType.RateOfChange or AlertConditionType.Predicted)
                continue;

            var target = new Target(
                classifier.Classify(snapshot.ConditionType, snapshot.ConditionParams),
                snapshot.Severity == AlertRuleSeverity.Critical);
            if (!intervals.TryGetValue(target, out var interval))
                continue;

            if (await alerts.GetRuleAsync(snapshot.Id, ct) is not { Rule.Renotify: null } record)
                continue;
            if (await rules.UpdateAsync(snapshot.Id, AlertRuleWrite.Of(record) with { Renotify = new AlertRenotify(interval) }, ct))
                moved++;
        }

        return moved;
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
