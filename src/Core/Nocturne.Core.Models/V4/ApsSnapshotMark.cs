namespace Nocturne.Core.Models.V4;

/// <summary>Where and when an <see cref="ApsSnapshot"/> was taken, without its contents.</summary>
public sealed record ApsSnapshotMark(Guid Id, string? LegacyId, string? Device, DateTime Timestamp);

/// <summary>The override object, active or not, that the status of an <see cref="ApsSnapshot"/> sent.</summary>
public sealed record SentOverride(ApsSnapshotMark Mark, string OverrideJson);
