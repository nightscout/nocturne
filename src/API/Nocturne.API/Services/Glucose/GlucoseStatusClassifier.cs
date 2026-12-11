using System.Text.Json;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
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
    TenantOverviewThresholds ResolveThresholds(IEnumerable<AlertRuleSnapshot> enabledRules);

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
    /// sit. Null when the classification fails, so the reading is served without its status rather than not at all.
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
                : classifier.ResolveThresholds(await alertRepository.GetEnabledRulesAsync(cancellationToken));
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
    private readonly TimeSpan _staleAfter;
    private readonly ILogger<GlucoseStatusClassifier> _logger;

    public GlucoseStatusClassifier(IConfiguration configuration, ILogger<GlucoseStatusClassifier> logger)
    {
        Defaults = new TenantOverviewThresholds(
            UrgentLow: configuration.GetValue("Thresholds:BgLow", ApplicationConstants.Web.Thresholds.BgLow),
            Low: configuration.GetValue("Thresholds:BgTargetBottom", ApplicationConstants.Web.Thresholds.BgTargetBottom),
            High: configuration.GetValue("Thresholds:BgTargetTop", ApplicationConstants.Web.Thresholds.BgTargetTop),
            UrgentHigh: configuration.GetValue("Thresholds:BgHigh", ApplicationConstants.Web.Thresholds.BgHigh));
        _staleAfter = TimeSpan.FromMinutes(configuration.GetValue("Overview:StaleAfterMinutes", 25));
        _logger = logger;
    }

    public TenantOverviewThresholds Defaults { get; }

    public TimeSpan StaleAfter => _staleAfter;

    public TenantOverviewThresholds ResolveThresholds(IEnumerable<AlertRuleSnapshot> enabledRules) =>
        ResolveThresholds(
            Defaults,
            ParseThresholdRules(enabledRules.Where(r => r.ConditionType == AlertConditionType.Threshold)));

    public GlucoseStatus Classify(
        double? mgdl,
        DateTime? readingTimestamp,
        DateTime? lastReadingAt,
        TenantOverviewThresholds thresholds,
        DateTime nowUtc) =>
        Classify(mgdl, readingTimestamp, lastReadingAt, thresholds, _staleAfter, nowUtc);

    private IEnumerable<(string Direction, double Value, AlertRuleSeverity Severity)> ParseThresholdRules(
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

            // A limit from a fact (a target, the newest reading) has no fixed value to bucket by.
            if (condition.Value is not { } value)
                continue;

            yield return (direction, (double)value, rule.Severity);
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
        if (mgdl is null) return GlucoseStatus.Unknown;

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
