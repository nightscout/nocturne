using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts.Conditions;

/// <summary>
/// Whether an auto-resolve tree can be true together with the condition it closes, so an alert can open
/// and close on one evaluation, which <see cref="AutoResolveSuggestion"/> never lets its own answer do.
/// It answers for one glucose threshold against one, each alone or inside a wait or a group of one, the
/// shape the suggestion gives a starter rule, and for a condition that waits until another alert is
/// <c>delivered</c> against a tree that closes while that alert is <c>firing</c>, as it is when it was muted. Any
/// other pair is not judged.
/// </summary>
internal static class AutoResolveOverlap
{
    /// <summary>The range a target is read from when the profile has none.</summary>
    private static readonly TargetRange NoSchedule = new(
        GlucoseConstants.TargetBottomMgdl.ToDecimal(), GlucoseConstants.TargetTopMgdl.ToDecimal());

    /// <param name="Low">The low end, in mg/dL.</param>
    /// <param name="High">The high end, in mg/dL.</param>
    public readonly record struct TargetRange(decimal Low, decimal High);

    /// <summary>
    /// Whether a glucose value, or the state of another alert, meets both <paramref name="condition"/> and <paramref name="autoResolve"/>,
    /// nodes as the rule editor holds them, under any of <paramref name="targets"/>, the ranges a limit
    /// that names a target can take. False when either cannot be read or is not such a threshold.
    /// </summary>
    public static bool Between(string condition, string autoResolve, IReadOnlyCollection<TargetRange> targets)
    {
        try
        {
            var (body, resolve) = (JsonNode.Parse(condition), JsonNode.Parse(autoResolve));
            if (ClosesOnAMutedAlert(body, resolve))
                return true;
            if (ThresholdOf(body) is not { } fires || ThresholdOf(resolve) is not { } closes)
                return false;
            return targets.DefaultIfEmpty(NoSchedule).Any(target => Meet(fires, closes, target));
        }
        catch (JsonException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            // A name given twice in one object, which the node model refuses when it is read.
            return false;
        }
    }

    private static bool ClosesOnAMutedAlert(JsonNode? body, JsonNode? resolve) =>
        AlertStateLeaves.WaitedOn(body).Where(p => AlertStateLeaves.StateOf(p) == "delivered").Select(AlertStateLeaves.AlertOf)
            .Intersect(AlertStateLeaves.ClosedBy(resolve).Where(p => AlertStateLeaves.StateOf(p) == "firing").Select(AlertStateLeaves.AlertOf))
            .Any(alert => !string.IsNullOrEmpty(alert));

    private static bool Meet(Threshold a, Threshold b, TargetRange target)
    {
        var (x, y) = (a.LimitIn(target), b.LimitIn(target));
        // A value just inside either limit, and each limit itself, stand for every value.
        const decimal inside = 0.0001m;
        return new[] { x, y, x - inside, x + inside, y - inside, y + inside }
            .Any(value => Holds(a.Operator, value, x) && Holds(b.Operator, value, y));
    }

    private static bool Holds(string op, decimal value, decimal limit) => op switch
    {
        "<" => value < limit,
        "<=" => value <= limit,
        ">" => value > limit,
        ">=" => value >= limit,
        "==" => value == limit,
        _ => false,
    };

    private readonly record struct Threshold(string Operator, string? Fact, decimal Amount)
    {
        public decimal LimitIn(TargetRange target) => Amount + Fact switch
        {
            "target_low" => target.Low,
            "target_high" => target.High,
            _ => 0m,
        };
    }

    private static Threshold? ThresholdOf(JsonNode? node)
    {
        if (node is not JsonObject condition || TextOf(condition["type"]) is not { } type
            || condition[type] is not JsonObject payload)
            return null;

        switch (type)
        {
            case "composite":
                return payload["conditions"] is JsonArray { Count: 1 } only ? ThresholdOf(only[0]) : null;
            case "sustained":
                return ThresholdOf(payload["child"]);
            case "threshold":
                if (TextOf(payload["operator"]) is not { } op)
                    return null;
                if (payload["value_from"] is not JsonObject from)
                    return NumberOf(payload["value"]) is { } value ? new Threshold(op, null, value) : null;
                return TextOf(from["fact"]) is { } fact and ("target_low" or "target_high")
                       && (from["offset"] is null ? 0m : NumberOf(from["offset"])) is { } offset
                    ? new Threshold(op, fact, offset)
                    : null;
            default:
                return null;
        }
    }

    private static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static decimal? NumberOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<decimal>(out var number) ? number : null;
}
