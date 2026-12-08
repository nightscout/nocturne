using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// How often a rule's open alert is sent again while nobody answers it, and the escalation level
/// each repeat reaches (docs/alerts/engine-semantics.md §6.5.7). The engine validates it and decides
/// every repeat; a rule without one repeats nothing.
/// </summary>
/// <param name="IntervalMinutes">Minutes from the last notification to the next repeat.</param>
public sealed record AlertRenotify(int IntervalMinutes)
{
    /// <summary>The longest repeat interval the engine accepts; the shortest is 1.</summary>
    public const int MaxIntervalMinutes = 1440;

    private readonly IReadOnlyList<AlertEscalationStep> _steps = [];

    /// <summary>
    /// From the <c>After</c>th repeat on, the alert is at <c>Level</c>; none keeps every repeat at
    /// level 0. An omitted or null list reads as none, as the engine reads it.
    /// </summary>
    public IReadOnlyList<AlertEscalationStep> Steps
    {
        get => _steps;
        init => _steps = value ?? [];
    }

    private static readonly JsonSerializerOptions Stored = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <summary>The highest level a step reaches, or 0 with no steps: no channel may wait for a higher one.</summary>
    [JsonIgnore]
    public int HighestLevel => Steps.Count == 0 ? 0 : Steps.Max(s => s.Level);

    /// <summary>The stored text, in the engine's wire shape (<c>interval_minutes</c>, <c>steps</c>).</summary>
    public static string? ToStored(AlertRenotify? renotify) =>
        renotify is null ? null : JsonSerializer.Serialize(renotify, Stored);

    /// <summary>
    /// The policy in stored text, or null for none. Text that does not read as one is none: every save
    /// is validated by the engine, so only a hand edit of the row stores such text.
    /// </summary>
    public static AlertRenotify? FromStored(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return null;
        try
        {
            return JsonSerializer.Deserialize<AlertRenotify>(stored, Stored);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>One escalation step of an <see cref="AlertRenotify"/>.</summary>
/// <param name="After">The repeat count the step starts at, from 1.</param>
/// <param name="Level">The level from that repeat on, from 1.</param>
public sealed record AlertEscalationStep(int After, int Level);
