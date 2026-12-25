using System.Text.Json;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.SetupHub;

/// <summary>
/// A starter rule as its preset in <see cref="AlertPresets"/> gives it. <paramref name="Operator"/>
/// is null for the one that is not a glucose threshold, which has no level to set.
/// </summary>
public sealed record StarterAlert(string Name, AlertPreset Preset, string? Operator, decimal DefaultMgdl);

/// <summary>
/// The one builder of the rule a starter kind makes when a tenant has none. The setup hub and the
/// demo seed both create their starter rules here, so a new tenant and a demo tenant get the same rule.
/// </summary>
public static class StarterAlertRules
{
    private static readonly IReadOnlyDictionary<StarterAlertKind, StarterAlert> Alerts =
        Enum.GetValues<StarterAlertKind>().ToDictionary(kind => kind, StarterOf);

    public static StarterAlert Of(StarterAlertKind kind) => Alerts[kind];

    /// <summary>
    /// The rule <paramref name="kind"/> makes, whose alerts go to <paramref name="channels"/>. <paramref name="mgdl"/> is the
    /// level in mg/dL; it is ignored for a kind that is not a glucose threshold.
    /// </summary>
    public static NewAlertRule Build(
        StarterAlertKind kind,
        decimal mgdl,
        AlertRouting routing,
        IRuleScopeClassifier scopeClassifier,
        bool isEnabled,
        IReadOnlyList<AlertRuleChannelWrite> channels)
    {
        var (name, preset, @operator, _) = Alerts[kind];
        var conditionType = preset.ConditionType!.Value;
        var conditionParams = @operator is null
            ? preset.ConditionParams!
            : ConditionSchema.Stamp(JsonSerializer.Serialize(new { @operator, value = mgdl }));
        var autoResolve = AutoResolveFor(kind, mgdl);

        return new NewAlertRule(
            new AlertRuleWrite(
                name, null, conditionType, conditionParams,
                scopeClassifier.Classify(conditionType, conditionParams), preset.Severity,
                IsEnabled: isEnabled, SortOrder: (int)kind, AllowThroughDnd: ThroughDnd(kind, routing),
                AutoResolveEnabled: autoResolve is not null, AutoResolveParams: autoResolve,
                ClientConfiguration: "{}"),
            channels,
            StarterKind: kind,
            Preset: preset.Id);
    }

    /// <summary>
    /// The resolve condition of a threshold starter whose preset closes on the opposite: glucose on
    /// the other side of the same level, as the rule editor stores a resolve tree of one condition.
    /// Null for a kind with no level or whose preset does not auto-resolve.
    /// </summary>
    public static string? AutoResolveFor(StarterAlertKind kind, decimal mgdl)
    {
        var (_, preset, @operator, _) = Alerts[kind];
        return @operator is null || !preset.AutoResolve
            ? null
            : AutoResolveSuggestion.For(
                ConditionSchema.Stamp(JsonSerializer.Serialize(new { type = "threshold", threshold = new { @operator, value = mgdl } })));
    }

    /// <summary>Urgent low always sounds through Do Not Disturb, and every rule does for a caregiver.</summary>
    public static bool ThroughDnd(StarterAlertKind kind, AlertRouting routing) =>
        kind == StarterAlertKind.UrgentLow || routing == AlertRouting.ToYouAsCaregiver;

    private static StarterAlert StarterOf(StarterAlertKind kind)
    {
        var preset = AlertPresets.Starter(kind);
        return kind switch
        {
            StarterAlertKind.UrgentLow => Threshold("Urgent low"),
            StarterAlertKind.Low => Threshold("Low"),
            StarterAlertKind.High => Threshold("High"),
            StarterAlertKind.NoReadings => new(
                $"No readings for {AlertPresets.StarterSignalLoss(kind).TimeoutMinutes} minutes", preset, null, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        StarterAlert Threshold(string name)
        {
            var condition = AlertPresets.StarterThreshold(kind);
            return new(name, preset, condition.Operator, condition.Value!.Value);
        }
    }
}
