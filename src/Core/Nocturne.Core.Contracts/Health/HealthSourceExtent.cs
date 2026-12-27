namespace Nocturne.Core.Contracts.Health;

/// <summary>A source of a health metric, and the times of its oldest and newest record.</summary>
/// <param name="DataSource">The <see cref="HealthSourceName"/>, or null for the records that name none.</param>
/// <param name="Oldest">When its oldest record was observed.</param>
/// <param name="Newest">When its newest record was observed.</param>
public sealed record HealthSourceExtent(string? DataSource, DateTime Oldest, DateTime Newest);

/// <summary>A day on which a source sent records of a health metric.</summary>
/// <param name="DataSource">The <see cref="HealthSourceName"/>, or null for the records that name none.</param>
/// <param name="Day">The day's index in the days asked about.</param>
/// <param name="CanOwn">
/// Whether a record of the source can stand for the day. A step record that may be a running counter cannot
/// (<see cref="Nocturne.Core.Models.StepCount.IsPossibleRunningTotal"/>): no total counts it, so the day would show no steps.
/// </param>
public sealed record HealthSourceDay(string? DataSource, int Day, bool CanOwn);
