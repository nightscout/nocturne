using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.DeviceStatuses;

/// <summary>An override span the delete of a device status deleted with it.</summary>
/// <param name="Span">The span as it was deleted.</param>
/// <param name="SentOverrideJson">The override the status sent, null when it is not stored.</param>
public sealed record RetractedOverride(StateSpan Span, string? SentOverrideJson);
