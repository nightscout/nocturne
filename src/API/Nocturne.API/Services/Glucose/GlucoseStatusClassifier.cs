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
    GlucoseStatusBounds Defaults { get; }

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
    Task<GlucoseStatusBounds> ResolveThresholdsAsync(
        IEnumerable<AlertRuleSnapshot> enabledRules, ITargetRangeResolver? targets, DateTime nowUtc, CancellationToken ct);

    /// <summary>
    /// Classifies a reading. <paramref name="lastReadingAt"/> stands in for the reading's time
    /// when the reading itself is not visible, so a tenant can still be reported stale.
    /// </summary>
    GlucoseStatus Classify(
        double? mgdl,
        DateTime? readingTimestamp,
        DateTime? lastReadingAt,
        GlucoseStatusBounds bounds,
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
            var bounds = reader.IsShare || !mayReadAlertRules
                ? classifier.Defaults
                : await classifier.ResolveThresholdsAsync(
                    await alertRepository.GetEnabledRulesAsync(cancellationToken), targets: null, nowUtc, cancellationToken);
            return classifier.Classify(mgdl, readingTimestamp, lastReadingAt: null, bounds, nowUtc);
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
        Defaults = new GlucoseStatusBounds(
            UrgentLow: Configured("<", "Thresholds:BgLow", ApplicationConstants.Web.Thresholds.BgLow),
            Low: Configured("<", "Thresholds:BgTargetBottom", ApplicationConstants.Web.Thresholds.BgTargetBottom),
            High: Configured(">", "Thresholds:BgTargetTop", ApplicationConstants.Web.Thresholds.BgTargetTop),
            UrgentHigh: Configured(">", "Thresholds:BgHigh", ApplicationConstants.Web.Thresholds.BgHigh));

        GlucoseStatusBound Configured(string @operator, string key, double fallback) =>
            GlucoseStatusBound.Of(@operator, configuration.GetValue(key, fallback));
        _logger = logger;
    }

    public GlucoseStatusBounds Defaults { get; }

    public TimeSpan StaleAfter { get; } = TimeSpan.FromMinutes(GlucoseConstants.StaleAfterMinutes);

    public async Task<GlucoseStatusBounds> ResolveThresholdsAsync(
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
            select (rule.Condition.Operator, (double)limit.Value, rule.Severity));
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
        GlucoseStatusBounds bounds,
        DateTime nowUtc) =>
        Classify(mgdl, readingTimestamp, lastReadingAt, bounds, StaleAfter, nowUtc);

    private IEnumerable<(ThresholdCondition Condition, AlertRuleSeverity Severity)> ParseThresholdRules(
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
            if (condition is null || ThresholdSide.Of(condition.Operator) is null)
            {
                if (condition is not null)
                    _logger.LogWarning("Threshold rule {RuleId} alerts on neither side; skipped", rule.Id);
                continue;
            }

            yield return (condition, rule.Severity);
        }
    }

    /// <summary>
    /// Overrides configuration defaults from the tenant's enabled threshold rules.
    /// Multiple rules in the same bucket resolve to the most conservative value
    /// (below: highest, above: lowest). The bounds stay in order, from UrgentLow up to
    /// UrgentHigh: a critical rule's limit moves the bounds inside it, so a reading beyond
    /// it shows as urgent, and a configured urgent bound gives way to the others. Where a low
    /// and a high limit cross, the low one gives way. A bound keeps whether its rule includes
    /// the limit, so a reading has the status of the alert it opens.
    /// </summary>
    internal static GlucoseStatusBounds ResolveThresholds(
        GlucoseStatusBounds defaults,
        IEnumerable<(string Operator, double Value, AlertRuleSeverity Severity)> rules)
    {
        GlucoseStatusBound? urgentLow = null, low = null, high = null, urgentHigh = null;

        foreach (var (@operator, value, severity) in rules)
        {
            var bound = GlucoseStatusBound.Of(@operator, value);
            switch (ThresholdSide.Of(@operator), severity)
            {
                case (ThresholdSide.Below, AlertRuleSeverity.Critical):
                    urgentLow = GlucoseStatusBound.Higher(urgentLow ?? bound, bound);
                    break;
                case (ThresholdSide.Below, _):
                    low = GlucoseStatusBound.Higher(low ?? bound, bound);
                    break;
                case (ThresholdSide.Above, AlertRuleSeverity.Critical):
                    urgentHigh = GlucoseStatusBound.Lower(urgentHigh ?? bound, bound);
                    break;
                case (ThresholdSide.Above, _):
                    high = GlucoseStatusBound.Lower(high ?? bound, bound);
                    break;
            }
        }

        if (urgentLow is { } criticalLow && urgentHigh is { } criticalHigh)
            urgentLow = GlucoseStatusBound.Lower(criticalLow, criticalHigh);

        GlucoseStatusBound WithinCritical(GlucoseStatusBound bound)
        {
            var raised = GlucoseStatusBound.Higher(bound, urgentLow ?? bound);
            return GlucoseStatusBound.Lower(raised, urgentHigh ?? raised);
        }

        var resolvedHigh = WithinCritical(high ?? defaults.High);
        var resolvedLow = GlucoseStatusBound.Lower(WithinCritical(low ?? defaults.Low), resolvedHigh);
        return new GlucoseStatusBounds(
            GlucoseStatusBound.Lower(urgentLow ?? defaults.UrgentLow, resolvedLow),
            resolvedLow,
            resolvedHigh,
            GlucoseStatusBound.Higher(urgentHigh ?? defaults.UrgentHigh, resolvedHigh));
    }

    internal static GlucoseStatus Classify(
        double? mgdl,
        DateTime? readingTimestamp,
        DateTime? lastReadingAt,
        GlucoseStatusBounds bounds,
        TimeSpan staleAfter,
        DateTime nowUtc)
    {
        var freshness = readingTimestamp ?? lastReadingAt;
        if (freshness is null) return GlucoseStatus.Unknown;
        if (nowUtc - freshness.Value > staleAfter) return GlucoseStatus.Stale;
        // An upload without a value is stored as 0, which is not a low.
        if (mgdl is not > 0) return GlucoseStatus.Unknown;

        // The alert engine compares decimals, and a reading converted from mmol/L can carry a binary tail.
        return (double)mgdl.Value.ToDecimal() switch
        {
            var v when bounds.UrgentLow.IsAbove(v) => GlucoseStatus.UrgentLow,
            var v when bounds.Low.IsAbove(v) => GlucoseStatus.Low,
            var v when !bounds.UrgentHigh.IsAbove(v) => GlucoseStatus.UrgentHigh,
            var v when !bounds.High.IsAbove(v) => GlucoseStatus.High,
            _ => GlucoseStatus.InRange,
        };
    }
}
