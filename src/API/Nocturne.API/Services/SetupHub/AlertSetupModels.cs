using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.SetupHub;

namespace Nocturne.API.Services.SetupHub;

/// <summary>Who the Alerts item sets alerts up for, from the onboarder's answer to who Nocturne is for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertRouting>))]
public enum AlertRouting
{
    /// <summary>The onboarder is the patient, or has not said: alerts come to them.</summary>
    ToYou,

    /// <summary>The onboarder cares for the patient: alerts come to them, overnight included.</summary>
    ToYouAsCaregiver,

    /// <summary>The onboarder is a helper: where alerts go is left to the person they hand over to.</summary>
    LeftForRecipient,
}

/// <summary>Where the starting points the Alerts item shows before the rules are saved came from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertThresholdSource>))]
public enum AlertThresholdSource
{
    /// <summary>Nocturne's own defaults, or the thresholds the person saved.</summary>
    Defaults,

    /// <summary>The alarm settings of the Nightscout site the person migrated from.</summary>
    Nightscout,
}

/// <param name="Kind">Which starter alert the rule is.</param>
/// <param name="RuleId">Null when there is no such rule: not saved yet, or deleted since.</param>
/// <param name="IsEnabled">Whether the rule is on; before any starter rule is saved, whether it starts on. A rule deleted since is off.</param>
/// <param name="Threshold">
/// In <see cref="AlertSetupStatus.GlucoseUnits"/>; null for <see cref="StarterAlertKind.NoReadings"/> and when
/// <paramref name="SetInRuleEditor"/>.
/// </param>
/// <param name="SetInRuleEditor">
/// The rule editor made the saved rule into more than a glucose threshold with a number, such as a limit read from
/// a target or a condition held for a time. The setup step has no level to offer for it, a level sent for it is
/// ignored, and a save leaves its conditions and resolve condition as they are.
/// </param>
/// <param name="HasOwnChannels">
/// Whether the saved rule has channels and sends elsewhere than the item shows: to other channels, or to them
/// at other levels or with other follow-ups.
/// A save that does not <see cref="SaveAlertSetupRequest.KeepChannels"/> replaces them.
/// </param>
/// <param name="OnlyToMembers">
/// Whether the saved rule sends only to other members in the app. No test alert goes to them, so the rule needs
/// another channel before the item can be done.
/// </param>
/// <param name="HasNoChannel">Whether the saved rule has no channel, so alerts no one.</param>
public record StarterAlertRule(
    StarterAlertKind Kind, Guid? RuleId, bool IsEnabled, decimal? Threshold, bool SetInRuleEditor = false,
    bool HasOwnChannels = false, bool OnlyToMembers = false, bool HasNoChannel = false);

/// <summary>A member of the tenant other than the caller, who can also be sent urgent low alerts.</summary>
public record AlertSetupMember(Guid SubjectId, string Name, bool AlertedToUrgentLows);

/// <param name="Routing">Who the alerts are set up for.</param>
/// <param name="GlucoseUnits">"mg/dl" or "mmol": the caller's units, which thresholds are read and written in.</param>
/// <param name="Saved">Whether the starter rules exist yet. Until they do, <paramref name="Rules"/> holds the starting points.</param>
/// <param name="Rules">One rule per starter alert kind: the saved rule, or its starting point.</param>
/// <param name="ThresholdsFrom"><see cref="AlertThresholdSource.Nightscout"/> only while <paramref name="Rules"/> holds starting points read from a migration.</param>
/// <param name="ToThisDevice">
/// Whether alerts come to the caller's own account in Nocturne rather than to <paramref name="Channels"/>.
/// Before the rules are saved, whether that is the suggested choice.
/// </param>
/// <param name="Channels">Where the first starter rule that sends to the caller or outside the app sends when not to this device, each with the state the rule editor shows for it.</param>
/// <param name="ChannelTypesOffered">The channel types that can be chosen instead of this device: those that deliver while Nocturne is closed.</param>
/// <param name="DeliversWhileClosed">Whether a saved destination that delivers now reaches the caller with no Nocturne page open.</param>
/// <param name="NeedsDeliveryWhileClosed">Whether the item needs such a destination to be done, as a caregiver's does.</param>
/// <param name="Verified">Whether the alerts that are on are known to reach someone (<see cref="AlertDeliveryCheck"/>): <paramref name="Problem"/> is null.</param>
/// <param name="Problem">What keeps them from it, a test not sent yet included.</param>
/// <param name="Members">The people who can also be sent urgent low alerts; only listed for <see cref="AlertRouting.ToYou"/>.</param>
/// <param name="RelayRequirement">
/// What the rules turned on need of the channels when some go through Nocturne Relay: the strictest
/// of theirs, since a change of the channels here gives every rule the same ones.
/// </param>
public record AlertSetupStatus(
    AlertRouting Routing,
    string GlucoseUnits,
    bool Saved,
    IReadOnlyList<StarterAlertRule> Rules,
    AlertThresholdSource ThresholdsFrom,
    bool ToThisDevice,
    IReadOnlyList<AlertRuleChannelResponse> Channels,
    IReadOnlyList<ChannelType> ChannelTypesOffered,
    bool DeliversWhileClosed,
    bool NeedsDeliveryWhileClosed,
    bool Verified,
    AlertsProblem? Problem,
    IReadOnlyList<AlertSetupMember> Members,
    RelayChannelRequirement RelayRequirement);

public record StarterAlertRuleRequest
{
    [JsonRequired]
    [EnumDataType(typeof(StarterAlertKind))]
    public StarterAlertKind Kind { get; init; }

    [JsonRequired]
    public bool IsEnabled { get; init; }

    /// <summary>In the caller's units. Required for an enabled rule of any kind but <see cref="StarterAlertKind.NoReadings"/>.</summary>
    public decimal? Threshold { get; init; }
}

public record SaveAlertSetupRequest
{
    [Required]
    public List<StarterAlertRuleRequest> Rules { get; init; } = [];

    /// <summary>
    /// Where every starter rule sends its alerts, or, with <see cref="KeepChannels"/>, each one this save creates.
    /// Null sends them to the caller on this device.
    /// </summary>
    public List<CreateAlertRuleChannelRequest>? Channels { get; init; }

    /// <summary>Whether each starter rule that exists keeps the channels it has.</summary>
    public bool KeepChannels { get; init; }
}

public record ConfirmSetupTestAlertRequest
{
    /// <summary>
    /// That the caller understands alerts sent only to this device show only while Nocturne is open.
    /// Required to confirm a test that reached no channel delivering while Nocturne is closed.
    /// </summary>
    public bool AcknowledgedOpenPageOnly { get; init; }

    /// <summary>
    /// The <see cref="AlertSetupDelivery.Id"/> of each delivery that arrived. Null says that the test
    /// arrived, without saying where, and counts for every channel it was sent to.
    /// </summary>
    public List<Guid>? Arrived { get; init; }
}

public record SetUrgentLowRecipientRequest
{
    [JsonRequired]
    public bool Alerted { get; init; }
}

/// <param name="Id">What <see cref="ConfirmSetupTestAlertRequest.Arrived"/> names the delivery by.</param>
/// <param name="ChannelType">The channel the delivery went to.</param>
/// <param name="Status">The delivery row's status: <c>pending</c>, <c>delivered</c> or <c>failed</c>.</param>
/// <param name="Destination">What tells two channels of one type apart: the channel's label, or its destination when it has none.</param>
/// <param name="DeliversWhileClosed">Whether the channel reaches the caller with no Nocturne page open.</param>
public record AlertSetupDelivery(
    Guid Id, ChannelType ChannelType, string Status, string Destination, bool DeliversWhileClosed);

/// <summary>A test alert sent from the Alerts item, and how far each of its deliveries got.</summary>
public record AlertSetupTest(Guid InstanceId, string RuleName, IReadOnlyList<AlertSetupDelivery> Deliveries);
