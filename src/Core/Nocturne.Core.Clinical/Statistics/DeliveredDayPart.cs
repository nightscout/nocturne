namespace Nocturne.Core.Clinical.Statistics;

/// <summary>The part of a delivered temp basal piece that ran in one local day.</summary>
/// <param name="StartMills">Where in the day it starts.</param>
/// <param name="Basal">Its basal, in units.</param>
/// <param name="Bolus">Its extended bolus insulin, in units.</param>
/// <param name="FromSchedule">Whether it is schedule a reader added (<see cref="StatisticsService.ScheduledBasalFillDevice"/>), not a record.</param>
public readonly record struct DeliveredDayPart(long StartMills, double Basal, double Bolus, bool FromSchedule);
