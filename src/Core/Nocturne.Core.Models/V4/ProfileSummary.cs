using Nocturne.Core.Models.SetupHub;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Consolidated view of all V4 profile data: therapy settings and all schedule types
/// </summary>
public class ProfileSummary
{
    /// <summary>
    /// The name of the default profile now: the one the calculations read when no profile switch is active.
    /// Null when no profile is stored. It can differ from the profile in use, which a switch selects, and from
    /// the row marked <see cref="V4.TherapySettings.IsDefault"/>, which can be missing.
    /// </summary>
    public string? DefaultProfileName { get; set; }

    /// <summary>
    /// The insulin action time the calculations use now and where it comes from, which need not be a stored
    /// profile's <see cref="V4.TherapySettings.Dia"/>
    /// </summary>
    public InsulinActionTime? ActionTime { get; set; }

    /// <summary>
    /// Where each stored profile comes from and whether its values can be changed here, one per profile name
    /// </summary>
    public IEnumerable<ProfileOrigin> Origins { get; set; } = [];

    /// <summary>
    /// The checks an editor flags a sensitivity or target value against that may be in the other glucose unit
    /// </summary>
    public IReadOnlyList<WrongUnitRule> WrongUnitRules => TherapyUnitPlausibility.Rules;

    /// <summary>
    /// Every stored profile with what can be done with it now, by name
    /// </summary>
    public IEnumerable<ProfileStanding> Standings { get; set; } = [];

    /// <summary>
    /// All therapy settings across all profile names
    /// </summary>
    public IEnumerable<TherapySettings> TherapySettings { get; set; } = [];

    /// <summary>
    /// All basal rate schedules across all profile names
    /// </summary>
    public IEnumerable<BasalSchedule> BasalSchedules { get; set; } = [];

    /// <summary>
    /// All carb ratio schedules across all profile names
    /// </summary>
    public IEnumerable<CarbRatioSchedule> CarbRatioSchedules { get; set; } = [];

    /// <summary>
    /// All insulin sensitivity schedules across all profile names
    /// </summary>
    public IEnumerable<SensitivitySchedule> SensitivitySchedules { get; set; } = [];

    /// <summary>
    /// All target range schedules across all profile names
    /// </summary>
    public IEnumerable<TargetRangeSchedule> TargetRangeSchedules { get; set; } = [];

    /// <summary>
    /// Change detection info for basal schedules within the requested period (null if no period specified)
    /// </summary>
    public ScheduleChangeInfo? BasalChanges { get; set; }

    /// <summary>
    /// Change detection info for carb ratio schedules within the requested period (null if no period specified)
    /// </summary>
    public ScheduleChangeInfo? CarbRatioChanges { get; set; }

    /// <summary>
    /// Change detection info for sensitivity schedules within the requested period (null if no period specified)
    /// </summary>
    public ScheduleChangeInfo? SensitivityChanges { get; set; }

    /// <summary>
    /// Change detection info for target range schedules within the requested period (null if no period specified)
    /// </summary>
    public ScheduleChangeInfo? TargetRangeChanges { get; set; }
}
