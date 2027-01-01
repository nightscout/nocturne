using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Which of a rule's channels a send goes to. <see cref="AlertDeliveryService"/> sends by it, and
/// <see cref="UnevaluableRuleNotice"/> tells the owner when it falls back from level 0.
/// </summary>
internal static class AlertSendLevel
{
    /// <summary>The channels a notice goes to: every channel but a device action, which acts on an alert.</summary>
    internal static IReadOnlyList<AlertRuleChannelSnapshot> NoticeChannels(IEnumerable<AlertRuleChannelSnapshot> channels) =>
        [.. channels.Where(c => c.ChannelType != ChannelType.DeviceAction)];

    /// <summary>
    /// The level a send at <paramref name="level"/> goes out at: the channels whose
    /// <see cref="AlertRuleChannelSnapshot.FromLevel"/> is at or below it, while one of them sends or
    /// was not judged (<see cref="AlertChannelVerdict.Unknown"/>), else the lowest level above it with
    /// a channel that does. A channel stops after its rule is saved with it at level 0, so without this
    /// the opening of a rule whose only level-0 channel stopped would reach no one. A mute does not
    /// count: it is one member's, and does not send the alert higher. A channel held while Nocturne
    /// Relay does not deliver (<see cref="AlertChannelState.RelayUnavailable"/>) counts as sending:
    /// the fallback channels carry its alert at its level. An alert screen does not count
    /// (<see cref="DeviceKinds.IsAlertScreen"/>).
    /// </summary>
    internal static int SentAt(IReadOnlyList<AlertRuleChannelSnapshot> channels, int level, AlertChannelStates states)
    {
        var live = channels
            .Where(c => !c.IsAlertScreen
                && states.Of(c) is { CarriesAlert: true } or { Unknown: true })
            .Select(c => c.FromLevel)
            .ToList();
        return live.Any(l => l <= level) ? level : live.DefaultIfEmpty(level).Min();
    }

    /// <summary>
    /// Whether the opening of a rule with <paramref name="channels"/> falls back from level 0
    /// (<see cref="SentAt"/>) while a channel a notice goes to sends, so the owner can be told. A rule
    /// whose channels all stop has no level to send its first alert to instead, and the owner's notice
    /// per channel (<see cref="IAlertChannelNotice"/>) is all that reaches anyone.
    /// </summary>
    internal static bool OpeningFallsBack(IReadOnlyList<AlertRuleChannelSnapshot> channels, AlertChannelStates states) =>
        SentAt(channels, 0, states) > 0 && SentAt(NoticeChannels(channels), 0, states) > 0;
}
