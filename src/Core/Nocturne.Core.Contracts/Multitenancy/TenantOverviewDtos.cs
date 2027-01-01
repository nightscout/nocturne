using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;

namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>Response envelope for the cross-tenant overview.</summary>
/// <param name="Tenants">
/// The people the query keeps. In its own order (<see cref="PeopleQuery.HasDefaultOrder"/>) people with a reason for
/// attention come first, by their most severe reason, then everyone by name. A sort by name, a Now column or a goal
/// column orders everyone by it alone; a fact or flagged filter with no sort orders everyone by name.
/// </param>
/// <param name="HiddenCount">
/// For one group's overview, how many people of the group, with access of the group's team that has not ended,
/// the caller cannot read. A number only: nothing of those people is in any response. Null for the overview of
/// everyone the caller follows.
/// </param>
/// <param name="PeopleWithRulesPending">
/// How many people the flag rules or the fact filters the read judges are still being checked for. A person whose goals
/// are still being read is not counted here: that is the state of their goals (<see cref="TenantOverviewGoals.State"/>).
/// Those people carry only the fixed reasons until a later read, and while the query has a fact filter they are left out
/// of it, since a person still being checked matches none. A page re-reads sooner while this is above zero. Zero when the read judges
/// neither.
/// </param>
/// <param name="RuleTeams">
/// The teams whose flag rules the read judged for at least one of its people, by name: each holds a rule and follows
/// one of them. Empty for a read of the fixed reasons only.
/// </param>
public record TenantOverviewResponse(
    List<TenantOverviewItem> Tenants, int? HiddenCount, int PeopleWithRulesPending, List<TenantOverviewRuleTeam> RuleTeams)
{
    /// <summary>
    /// How many people a filter leaves out while it is still being checked for them: everyone a fact filter waits on
    /// (<see cref="PeopleWithRulesPending"/>), whatever the other filters say of them, and those whose goals are still being
    /// read under a filter for a goal not met. The list may grow by them on a later read, which a page makes soon.
    /// </summary>
    public int PeopleLeftOutPending { get; init; }

    /// <summary>
    /// The server's time of this answer in Unix milliseconds, so a page tells the ages in it by the server's clock.
    /// 0 for a caller who has no people.
    /// </summary>
    public long ServerMills { get; init; }
}

/// <summary>A team whose flag rules a read judged, as a reason it gives names it.</summary>
public record TenantOverviewRuleTeam(Guid Id, string Name);

/// <summary>
/// The flag rules a read of people judges beside the fixed reasons every view of them has. A read that names none
/// reads <see cref="Fixed"/>, so a caller that does not know of rules starts no judging of them.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<OverviewRuleSet>))]
public enum OverviewRuleSet
{
    /// <summary>The fixed reasons only.</summary>
    Fixed,

    /// <summary>
    /// The fixed reasons and the rules of the teams the caller is staff of, for a view that is not the caller's alone,
    /// such as the wall: each person is judged by the rules of the teams that follow them.
    /// </summary>
    Team,

    /// <summary>The fixed reasons, the teams' rules and the caller's own flag rules, for a view only the caller sees.</summary>
    All,
}

/// <summary>
/// Per-tenant overview entry. <paramref name="ActiveAlertCount"/> and
/// <paramref name="HighestActiveSeverity"/> are null when the caller's effective
/// permissions on the tenant do not satisfy alerts read.
/// </summary>
/// <param name="TenantId">The person's tenant.</param>
/// <param name="Slug">The tenant's subdomain.</param>
/// <param name="DisplayName">The name people see.</param>
/// <param name="LastReadingAt">
/// When the latest reading with a value was taken, which is before a <paramref name="Latest"/> left out for having none; null when there is none the caller may read.
/// </param>
/// <param name="Latest">The latest reading, or null when there is none the caller may read, it has no value or the read of the person failed.</param>
/// <param name="Status">
/// How the latest reading stands against <paramref name="Thresholds"/>, or that it is stale.
/// </param>
/// <param name="Thresholds">The thresholds in mg/dL the person's readings are judged by.</param>
/// <param name="ActiveAlertCount">How many of the person's alerts are active.</param>
/// <param name="HighestActiveSeverity">
/// The highest severity among the active alerts; null when none is active.
/// </param>
/// <param name="RecentReadings">Canonical readings of the last 3 hours, oldest first, at most one per
/// 5-minute bucket. Empty when there are none.</param>
/// <param name="Therapy">Null when the caller's effective permissions on the tenant do not satisfy
/// treatments read.</param>
/// <param name="Devices">Null when the caller's effective permissions on the tenant do not satisfy
/// devices read.</param>
/// <param name="Trackers">Null when the caller's effective permissions on the tenant do not satisfy
/// alerts read.</param>
/// <param name="Attention">Why the person needs attention, most severe first. Empty when they do not.</param>
/// <param name="FirstGroupId">
/// On the overview of everyone the caller follows, the first of the caller's own groups that holds the person, in
/// the order the groups read lists them; null when none does, and on every other read. One id rather than the
/// person's groups, so the caller learns only the heading the person is listed under.
/// </param>
public record TenantOverviewItem(
    Guid TenantId,
    string Slug,
    string DisplayName,
    DateTime? LastReadingAt,
    TenantOverviewReading? Latest,
    GlucoseStatus Status,
    TenantOverviewThresholds Thresholds,
    int? ActiveAlertCount,
    AlertRuleSeverity? HighestActiveSeverity,
    List<TenantOverviewPoint> RecentReadings,
    TenantOverviewTherapy? Therapy,
    TenantOverviewDevices? Devices,
    List<V4TrackerStatus>? Trackers,
    List<TenantOverviewAttention> Attention,
    Guid? FirstGroupId)
{
    /// <summary>
    /// The person's goals in force, as the caller reads them there. Null when neither the read asked for goals nor its
    /// query needs them (<see cref="PeopleQuery.NeedsGoals"/>), and when
    /// the caller's scopes there do not satisfy reports read. A person whose reads failed has
    /// the failed state and no goals.
    /// </summary>
    public TenantOverviewGoals? Goals { get; init; }
}

/// <summary>Whether a person's goals have their figures.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TenantOverviewGoalsState>))]
public enum TenantOverviewGoalsState
{
    /// <summary>Every goal the caller can check has its progress.</summary>
    Judged,

    /// <summary>A figure is still being read. The goals carry no progress until a later read, which a page makes soon.</summary>
    Pending,

    /// <summary>A figure, or the goals themselves, could not be read. The goals carry no progress.</summary>
    Failed,
}

/// <summary>
/// A person's goals in force for the caller, whoever set them, each judged under the caller's scopes on the person's
/// tenant as the person's own goals read judges it. A proposal and a goal no longer in force are not listed.
/// </summary>
/// <param name="State">Whether the goals have their figures.</param>
/// <param name="Goals">
/// The goals, oldest first. A goal the caller cannot check carries the reason and no progress
/// (<see cref="GoalView.Uncheckable"/>).
/// </param>
/// <param name="Met">How many of <paramref name="Judged"/> are met.</param>
/// <param name="Judged">How many goals were judged met or not met.</param>
/// <param name="NotJudged">
/// How many goals have neither judgement: the caller cannot check the fact, the period has no data or too little, or
/// <paramref name="State"/> is not judged. They are in neither <paramref name="Met"/> nor <paramref name="Judged"/>.
/// </param>
public sealed record TenantOverviewGoals(
    TenantOverviewGoalsState State,
    IReadOnlyList<GoalView> Goals,
    int Met,
    int Judged,
    int NotJudged);

/// <summary>
/// A glucose reading on the overview trace. <paramref name="StartsRun"/> when readings are missing
/// before it, so the line starts here instead of joining the one before.
/// </summary>
public record TenantOverviewPoint(DateTime Timestamp, double Mgdl, bool StartsRun = false);

/// <summary>Insulin and carbs on board now. A figure is zero while its <c>Known</c> flag is false.</summary>
public record TenantOverviewTherapy(double Iob, bool IobKnown, double Cob, bool CobKnown);

/// <summary>
/// Latest pump levels. Each is null when no snapshot reported it. <c>ReservoirAt</c> and <c>PumpBatteryAt</c> are when
/// each was true: the pump clock of the snapshot it came from, or its upload time when it has none.
/// </summary>
public record TenantOverviewDevices(double? ReservoirUnits, DateTime? ReservoirAt, int? PumpBatteryPercent, DateTime? PumpBatteryAt);

/// <summary>Why a person needs attention.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TenantOverviewAttentionKind>))]
public enum TenantOverviewAttentionKind
{
    /// <summary>The status is urgent low, low or urgent high.</summary>
    GlucoseOutOfRange,

    /// <summary>The status is stale, or the person has no reading.</summary>
    NoRecentReading,

    /// <summary>An alert excursion is active.</summary>
    ActiveAlert,

    /// <summary>A tracker is at warn urgency or above.</summary>
    TrackerDue,

    /// <summary>A figure met a flag rule of the caller's or of a team of theirs (<see cref="TenantOverviewAttention.Rule"/>).</summary>
    FlagRule,
}

/// <summary>
/// A reason a person needs attention. The value fields a kind does not use are null.
/// </summary>
/// <param name="Kind">Why the person needs attention.</param>
/// <param name="Level">How severe the reason is.</param>
/// <param name="MinutesSinceReading">For <see cref="TenantOverviewAttentionKind.NoRecentReading"/>:
/// null when the caller can see no reading time for the person.</param>
/// <param name="TrackerName">For <see cref="TenantOverviewAttentionKind.TrackerDue"/>.</param>
/// <param name="HoursUntilEvent">For <see cref="TenantOverviewAttentionKind.TrackerDue"/>: null for a
/// tracker that is not an event.</param>
public record TenantOverviewAttention(
    TenantOverviewAttentionKind Kind,
    NotificationUrgency Level,
    int? MinutesSinceReading = null,
    string? TrackerName = null,
    double? HoursUntilEvent = null)
{
    /// <summary>For <see cref="TenantOverviewAttentionKind.FlagRule"/>: the rule and the figure that met it.</summary>
    public TenantOverviewRuleReason? Rule { get; init; }

    /// <summary>
    /// For <see cref="TenantOverviewAttentionKind.ActiveAlert"/>: the names of the rules whose alerts are active, most
    /// severe first, each once. An alert whose rule is gone has no name here, so the list can be shorter than the count.
    /// </summary>
    public IReadOnlyList<string>? AlertNames { get; init; }
}

/// <summary>
/// A figure of a person that met a flag rule of the caller's or of a team of theirs. A fact, stated as it is: never
/// advice.
/// </summary>
/// <param name="RuleId">The flag rule that was met.</param>
/// <param name="Source">Whether the rule is the caller's own or a team's.</param>
/// <param name="Team">For a <see cref="FlagRuleSource.Team"/> rule, the team that holds it.</param>
/// <param name="Dataset">The report dataset the fact comes from.</param>
/// <param name="Field">The field of <paramref name="Dataset"/> the rule checks.</param>
/// <param name="Label">The fact's label, as the flag facts list gives it.</param>
/// <param name="Unit">The unit of <paramref name="Value"/> and <paramref name="RuleValue"/>: mg/dL for glucose.</param>
/// <param name="Glucose">What the figure measures in glucose, so a reader sees it in their own unit.</param>
/// <param name="Range">For a glucose time figure, the target range it is measured against: consensus or own.</param>
/// <param name="Value">The person's figure.</param>
/// <param name="Comparison">
/// How <paramref name="Value"/> was compared with <paramref name="RuleValue"/>.
/// </param>
/// <param name="RuleValue">The value the rule was set to, in <paramref name="Unit"/>.</param>
/// <param name="Days">The last N days a period fact covers; null for a fact as it is now.</param>
/// <param name="From">The start of the period the figure was read over; null for a fact as it is now.</param>
/// <param name="To">The end of that period.</param>
/// <param name="Bound">For an own-range fact, the person's own target range the figure was measured against.</param>
/// <param name="Coverage">
/// The percent of the period the data covers, only when it is below the mark a figure is judged sufficient at.
/// </param>
/// <param name="Band">
/// For a consensus glucose band, its edges as the figure was counted: a band of the target range follows the person's
/// target group.
/// </param>
public record TenantOverviewRuleReason(
    Guid RuleId,
    FlagRuleSource Source,
    TenantOverviewRuleTeam? Team,
    string Dataset,
    string Field,
    string Label,
    string? Unit,
    FlagFactGlucose Glucose,
    string? Range,
    double Value,
    FlagRuleComparison Comparison,
    double RuleValue,
    int? Days,
    DateTime? From,
    DateTime? To,
    TenantOverviewRuleBound? Bound,
    double? Coverage,
    TenantOverviewRuleBand? Band = null);

/// <summary>A glucose band's edges, in mg/dL; null on the side the band is open.</summary>
public record TenantOverviewRuleBand(double? FromMgdl, double? ToMgdl);

/// <summary>
/// A person's own target range, in mg/dL. With <paramref name="VariesOverDay"/> the range changes over
/// the day, so <paramref name="Low"/> and <paramref name="High"/> are its widest edges.
/// </summary>
public record TenantOverviewRuleBound(double Low, double High, bool VariesOverDay);

/// <summary>Latest canonical glucose reading for a tenant.</summary>
/// <param name="Mgdl">The reading, in mg/dL.</param>
/// <param name="Delta">The change over 5 minutes, in mg/dL; null when the recent readings give none.</param>
/// <param name="Direction">The trend arrow the sensor or uploader sent.</param>
/// <param name="TrendRate">The rate of change, in mg/dL a minute.</param>
/// <param name="Timestamp">When it was read.</param>
/// <param name="OutsideSensorRange"><inheritdoc cref="SensorGlucose.OutsideSensorRange"/></param>
public record TenantOverviewReading(
    double Mgdl,
    double? Delta,
    GlucoseDirection? Direction,
    double? TrendRate,
    DateTime Timestamp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SensorRangeSide? OutsideSensorRange = null);

/// <summary>Resolved classification thresholds (mg/dL) for a tenant.</summary>
public record TenantOverviewThresholds(double UrgentLow, double Low, double High, double UrgentHigh);
