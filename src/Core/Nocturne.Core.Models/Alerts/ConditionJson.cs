using System.Text.Json;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// JSON options for the condition models (<see cref="ConditionNode"/> and its payloads): snake_case
/// property names, matched exactly (docs/alerts/engine-semantics.md §1.1).
/// </summary>
public static class ConditionJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
}
