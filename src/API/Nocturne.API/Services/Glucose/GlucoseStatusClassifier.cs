using System.Text.Json;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Classifies a tenant's latest glucose reading into a <see cref="GlucoseStatus"/> against
/// thresholds resolved from configuration and the tenant's enabled threshold alert rules.
/// </summary>
public interface IGlucoseStatusClassifier
{
    /// <summary>Configured thresholds, before any tenant rule overrides them.</summary>
    TenantOverviewThresholds Defaults { get; }

    /// <summary>How old a reading may be before <see cref="Classify"/> returns <see cref="GlucoseStatus.Stale"/>.</summary>
    TimeSpan StaleAfter { get; }

    /// <summary>
    /// Resolves the thresholds from the tenant's enabled alert rules. Rules other than threshold
    /// rules are ignored. A caller that cannot read <c>alert_rules</c> classifies against
    /// <see cref="Defaults"/> and does not call this; see
    /// <see cref="GlucoseStatusClassifierExtensions.ClassifyForReaderAsync"/>.
    /// </summary>
    /// <param name="enabledRules">The tenant's enabled rules.</param>
    /// <param name="targets">Reads the tenant's target range for a limit that names it, from the scope the rules
    /// were read in. Null for a reader without <see cref="Core.Models.Authorization.Scope.TherapyRead"/>: the
    /// thresholds would tell the target, so a rule whose limit names it is left out, as it is when the target is unknown.</param>
    /// <param name="nowUtc">The instant whose target is in effect.</param>
    /// <param name="ct">Stops the read.</param>
    Task<TenantOverviewThresholds> ResolveThresholdsAsync(
        IEnumerable<AlertRuleSnapshot> enabledRules, ITargetRangeResolver? targets, DateTime nowUtc, CancellationToken ct);

    /// <summary>
    /// Classifies a reading. <paramref name="lastReadingAt"/> stands in for the reading's time
    /// when the reading itself is not visible, so a tenant can still be reported stale.
    /// </summary>
    GlucoseStatus Classify(
        double? mgdl,
        DateTime? readingTimestamp,
        DateTime? lastReadingAt,
        TenantOverviewThresholds thresholds,
        DateTime nowUtc);
}

/// <summary>Classifies a reading for the request's reader.</summary>
public static class GlucoseStatusClassifierExtensions
{
    /// <summary>
    /// Classifies a reading against the thresholds the reader may see: the tenant's rules when the caller says
    /// its reader <paramref name="mayReadAlertRules"/> and the reader is not a public share, which never may;
    /// otherwise <see cref="IGlucoseStatusClassifier.Defaults"/>, so the status tells nothing of where the rules
    /// sit. A rule whose limit names a target is left out, because no clock face, the one reader here, serves the therapy
    /// profile. Null when the classification fails, so the reading is served without its status rather than not at all.
    /// </summary>
    public static async Task<GlucoseStatus?> ClassifyForReaderAsync(
        this IGlucoseStatusClassifier classifier,
        IAlertRepository alertRepository,
        ICategoryReadContext reader,
        bool mayReadAlertRules,
        double? mgdl,
        DateTime readingTimestamp,
        DateTime nowUtc,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var thresholds = reader.IsShare || !mayReadAlertRules
                ? classifier.Defaults
                : await classifier.ResolveThresholdsAsync(
                    await alertRepository.GetEnabledRulesAsync(cancellationToken), targets: null, nowUtc, cancellationToken);
            return classifier.Classify(mgdl, readingTimestamp, lastReadingAt: null, thresholds, nowUtc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Error classifying the current glucose reading");
            return null;
        }
    }
}

/// <inheritdoc />
public class GlucoseStatusClassifier : IGlucoseStatusClassifier
{
    private readonly ILogger<GlucoseStatusClassifier> _logger;

    public GlucoseStatusClassifier(IConfiguration configuration, ILogger<GlucoseStatusClassifier> logger)
    {
        Defaults = new TenantOverviewThresholds(
            UrgentLow: configuration.GetValue("Thresholds:BgLow", ApplicationConstants.Web.Thresholds.BgLow),
            Low: configuration.GetValue("Thresholds:BgTargetBottom", ApplicationConstants.Web.Thresholds.BgTargetBottom),
            High: configuration.GetValue("Thresholds:BgTargetTop", ApplicationConstants.Web.Thresholds.BgTargetTop),
            UrgentHigh: configuration.GetValue("Thresholds:BgHigh", ApplicationConstants.Web.Thresholds.BgHigh));
        _logger = logger;
    }

    public TenantOverviewThresholds Defaults { get; }

    public TimeSpan StaleAfter { get; } = TimeSpan.FromMinutes(GlucoseConstants.StaleAfterMinutes);

    public async Task<TenantOverviewThresholds> ResolveThresholdsAsync(
        IEnumerable<AlertRuleSnapshot> enabledRules, ITargetRangeResolver? targets, DateTime nowUtc, CancellationToken ct)
    {
        var rules = ParseThresholdRules(enabledRules.Where(r => r.ConditionType == AlertConditionType.Threshold)).ToList();
        var target = targets is not null && rules.Any(r => r.Condition is { Value: null, ValueFrom: not null })
            ? await FindTargetAsync(targets, nowUtc, ct)
            : null;

        return ResolveThresholds(
            Defaults,
            from rule in rules
            let limit = LimitOf(rule.Condition, target)
            where limit is not null
            select (rule.Direction, (double)limit.Value, rule.Severity));
    }

    /// <summary>The target in effect; null when there is none or it cannot be read, as the alert engine has it.</summary>
    private async Task<(decimal Low, decimal High)?> FindTargetAsync(
        ITargetRangeResolver targets, DateTime nowUtc, CancellationToken ct)
    {
        try
        {
            return await targets.FindBGTargetRangeAsync(nowUtc.ToMills(), ct: ct) is { } target
                ? (target.Low.ToDecimal(), target.High.ToDecimal())
                : null;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Failed to resolve the target range; threshold rules whose limit names it are left out");
            return null;
        }
    }

    private static decimal? LimitOf(ThresholdCondition condition, (decimal Low, decimal High)? target) =>
        condition.Value ?? condition.ValueFrom switch
        {
            { Fact: AlertLimitFact.TargetLow } from => target?.Low + (from.Offset ?? 0),
            { Fact: AlertLimitFact.TargetHigh } from => target?.High + (from.Offset ?? 0),
            _ => null,
        };

    public GlucoseStatus Classify(
        double? mgdl,
        DateTime? readingTimestamp,
        DateTime? lastReadingAt,
        TenantOverviewThresholds thresholds,
        DateTime nowUtc) =>
        Classify(mgdl, readingTimestamp, lastReadingAt, thresholds, StaleAfter, nowUtc);

    private IEnumerable<(string Direction, ThresholdCondition Condition, AlertRuleSeverity Severity)> ParseThresholdRules(
        IEnumerable<AlertRuleSnapshot> rules)
    {
        foreach (var rule in rules)
        {
            ThresholdCondition? condition;
            try
            {
                condition = JsonSerializer.Deserialize<ThresholdCondition>(rule.ConditionParams, ConditionJson.Options);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Unparseable threshold condition params for rule {RuleId}", rule.Id);
                continue;
            }

            // An `==` threshold, or one whose operator is absent (STJ materializes the record
            // with a null Operator), alerts on neither side and cannot be bucketed.
            if (condition is null || ThresholdSide.Of(condition.Operator) is not { } direction)
            {
                if (condition is not null)
                    _logger.LogWarning("Threshold rule {RuleId} alerts on neither side; skipped", rule.Id);
                continue;
            }

            yield return (direction, condition, rule.Severity);
        }
    }

    /// <summary>
    /// Overrides configuration defaults from the tenant's enabled threshold rules.
    /// Multiple rules in the same bucket resolve to the most conservative value
    /// (below: highest, above: lowest); urgent bounds are then clamped so
    /// UrgentLow &lt;= Low and High &lt;= UrgentHigh, and finally Low is clamped
    /// to High so the in-range band cannot invert.
    /// </summary>
    internal static TenantOverviewThresholds ResolveThresholds(
        TenantOverviewThresholds defaults,
        IEnumerable<(string Direction, double Value, AlertRuleSeverity Severity)> rules)
    {
        double? urgentLow = null, low = null, high = null, urgentHigh = null;

        foreach (var (direction, value, severity) in rules)
        {
            if (string.IsNullOrEmpty(direction)) continue;

            switch (direction, severity)
            {
                case ("below", AlertRuleSeverity.Critical):
                    urgentLow = Math.Max(urgentLow ?? double.MinValue, value);
                    break;
                case ("below", _):
                    low = Math.Max(low ?? double.MinValue, value);
                    break;
                case ("above", AlertRuleSeverity.Critical):
                    urgentHigh = Math.Min(urgentHigh ?? double.MaxValue, value);
                    break;
                case ("above", _):
                    high = Math.Min(high ?? double.MaxValue, value);
                    break;
            }
        }

        var resolved = new TenantOverviewThresholds(
            urgentLow ?? defaults.UrgentLow,
            low ?? defaults.Low,
            high ?? defaults.High,
            urgentHigh ?? defaults.UrgentHigh);

        resolved = resolved with
        {
            UrgentLow = Math.Min(resolved.UrgentLow, resolved.Low),
            UrgentHigh = Math.Max(resolved.UrgentHigh, resolved.High),
        };

        // A "below" rule above the high bound (e.g. below-200 with High=180) would invert
        // the in-range band; keep Low <= High (and UrgentLow <= the clamped Low) so
        // classification stays ordered.
        var clampedLow = Math.Min(resolved.Low, resolved.High);
        return resolved with
        {
            Low = clampedLow,
            UrgentLow = Math.Min(resolved.UrgentLow, clampedLow),
        };
    }

    /// <summary>
    /// Boundary values are in range / non-urgent (strict comparisons throughout).
    /// </summary>
    internal static GlucoseStatus Classify(
        double? mgdl,
        DateTime? readingTimestamp,
        DateTime? lastReadingAt,
        TenantOverviewThresholds thresholds,
        TimeSpan staleAfter,
        DateTime nowUtc)
    {
        var freshness = readingTimestamp ?? lastReadingAt;
        if (freshness is null) return GlucoseStatus.Unknown;
        if (nowUtc - freshness.Value > staleAfter) return GlucoseStatus.Stale;
        // An upload without a value is stored as 0, which is not a low.
        if (mgdl is not > 0) return GlucoseStatus.Unknown;

        return mgdl.Value switch
        {
            var v when v < thresholds.UrgentLow => GlucoseStatus.UrgentLow,
            var v when v < thresholds.Low => GlucoseStatus.Low,
            var v when v > thresholds.UrgentHigh => GlucoseStatus.UrgentHigh,
            var v when v > thresholds.High => GlucoseStatus.High,
            _ => GlucoseStatus.InRange,
        };
    }
}
