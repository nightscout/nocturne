using Nocturne.Core.Models.Alerts;

namespace Nocturne.Services.Demo.Services;

/// <summary>
/// A starter alert the demo seeds. The rule itself is what a new tenant gets for the
/// <paramref name="Kind"/>; the seed adds only the description and, for a glucose threshold, the
/// level its historical episodes are cut at.
/// </summary>
public sealed record AlertRuleSeed(
    StarterAlertKind Kind,
    string Description,
    double? EpisodeBelow = null,
    double? EpisodeAbove = null);

/// <summary>
/// Default alert rules for seeded tenants, plus an episode tracker that derives
/// realistic historical alarm firings from the generated glucose stream itself,
/// so the alert history lines up with the excursions visible on the chart.
/// </summary>
public static class DemoAlertSeeds
{
    /// <summary>
    /// A standard T1D alert set. Rules with <see cref="AlertRuleSeed.EpisodeBelow"/>
    /// or <see cref="AlertRuleSeed.EpisodeAbove"/> also get historical
    /// excursions from the glucose stream.
    /// </summary>
    public static IReadOnlyList<AlertRuleSeed> Defaults { get; } =
    [
        Threshold(StarterAlertKind.UrgentLow),
        Threshold(StarterAlertKind.Low),
        Threshold(StarterAlertKind.High),
        SignalLoss(StarterAlertKind.NoReadings),
    ];

    private static AlertRuleSeed Threshold(StarterAlertKind kind)
    {
        var condition = AlertPresets.StarterThreshold(kind);
        var below = condition.Operator == "<";
        var level = (int)condition.Value!.Value;
        return new AlertRuleSeed(
            kind,
            $"Glucose {(below ? "below" : "above")} {level} mg/dL",
            EpisodeBelow: below ? level : null,
            EpisodeAbove: below ? null : level);
    }

    private static AlertRuleSeed SignalLoss(StarterAlertKind kind) =>
        new(kind, $"No CGM readings for {AlertPresets.StarterSignalLoss(kind).TimeoutMinutes} minutes");

    /// <summary>
    /// A contiguous out-of-range episode for one seeded rule, with the silence a rule that supersedes
    /// it puts on it (docs/alerts/engine-semantics.md 6.5.6).
    /// </summary>
    /// <param name="Kind">The starter rule the episode belongs to.</param>
    /// <param name="StartUtc">When the episode opened.</param>
    /// <param name="EndUtc">When the episode closed.</param>
    /// <param name="OpenedSilent">A superseding rule was open when the episode opened: it has no opening notification.</param>
    /// <param name="SilencedAtClose">
    /// Since when the episode still held its silence when it closed, which is what the excursion row keeps;
    /// null when its last silence was released before it closed.
    /// </param>
    /// <param name="FirstReleaseUtc">When an episode that opened silent was first released.</param>
    public sealed record GlucoseEpisode(
        StarterAlertKind Kind,
        DateTime StartUtc,
        DateTime EndUtc,
        bool OpenedSilent = false,
        DateTime? SilencedAtClose = null,
        DateTime? FirstReleaseUtc = null)
    {
        /// <summary>When the episode's one seeded notification is sent, or null when it sends none.</summary>
        public DateTime? NotifiedAtUtc => OpenedSilent ? FirstReleaseUtc : StartUtc;
    }

    /// <summary>
    /// Streaming threshold-crossing detector. Feed glucose readings in
    /// chronological order; completed episodes accumulate in
    /// <see cref="Episodes"/> (call <see cref="Flush"/> after the last reading
    /// to close any still-open episode at the stream end). Episodes shorter
    /// than 15 minutes are dropped: a single stray reading is not an alarm.
    /// A superseded rule still opens its episode, as the engine opens it.
    /// </summary>
    public sealed class GlucoseEpisodeTracker
    {
        private static readonly TimeSpan MinDuration = TimeSpan.FromMinutes(15);

        private sealed class RuleState
        {
            public required AlertRuleSeed Rule;
            public DateTime? OpenedAt;
        }

        private readonly List<RuleState> _states;
        private readonly List<GlucoseEpisode> _episodes = [];
        private DateTime _lastSeen;

        public GlucoseEpisodeTracker(IEnumerable<AlertRuleSeed> rules)
        {
            _states = rules
                .Where(r => r.EpisodeBelow.HasValue || r.EpisodeAbove.HasValue)
                .Select(r => new RuleState { Rule = r })
                .ToList();
        }

        private static bool Supersedes(RuleState higher, RuleState lower) =>
            AlertPresets.Supersedes(
                AlertPresets.Starter(higher.Rule.Kind).Id,
                AlertPresets.Starter(lower.Rule.Kind).Id);

        public IReadOnlyList<GlucoseEpisode> Episodes => _episodes;

        public void Observe(DateTime utc, double? sgv)
        {
            if (sgv is not { } value)
                return;
            _lastSeen = utc;

            foreach (var state in _states)
            {
                var outOfRange =
                    (state.Rule.EpisodeBelow is { } below && value < below)
                    || (state.Rule.EpisodeAbove is { } above && value > above);

                if (outOfRange)
                {
                    state.OpenedAt ??= utc;
                }
                else if (state.OpenedAt is { } openedAt)
                {
                    Close(state, openedAt, utc);
                }
            }
        }

        /// <summary>Close episodes still open at the end of the stream.</summary>
        public void Flush()
        {
            foreach (var state in _states)
            {
                if (state.OpenedAt is { } openedAt)
                    Close(state, openedAt, _lastSeen);
            }
        }

        private void Close(RuleState state, DateTime openedAt, DateTime endedAt)
        {
            state.OpenedAt = null;
            if (endedAt - openedAt >= MinDuration)
                _episodes.Add(Episode(state, openedAt, endedAt));
        }

        private GlucoseEpisode Episode(RuleState lower, DateTime openedAt, DateTime endedAt)
        {
            var silencers = _states.Where(higher => Supersedes(higher, lower)).Select(h => h.Rule.Kind).ToList();
            var silences = _episodes
                .Where(e => silencers.Contains(e.Kind) && e.StartUtc < endedAt && e.EndUtc > openedAt)
                .Select(e => (From: e.StartUtc > openedAt ? e.StartUtc : openedAt, To: e.EndUtc))
                .Concat(_states
                    .Where(h => silencers.Contains(h.Rule.Kind) && h.OpenedAt is { } open && open < endedAt)
                    .Select(h => (From: h.OpenedAt!.Value > openedAt ? h.OpenedAt.Value : openedAt, To: DateTime.MaxValue)))
                .ToList();

            var holdingAtClose = silences.Where(s => s.To >= endedAt).Select(s => s.From).ToList();
            var opening = silences.Where(s => s.From == openedAt).ToList();
            var openedSilent = opening.Count > 0;
            DateTime? release = null;
            if (openedSilent)
            {
                var releasedAt = opening.Max(s => s.To);
                while (silences.Any(s => s.From <= releasedAt && s.To > releasedAt))
                    releasedAt = silences.Where(s => s.From <= releasedAt && s.To > releasedAt).Max(s => s.To);
                release = releasedAt < endedAt ? releasedAt : null;
            }

            return new GlucoseEpisode(
                lower.Rule.Kind,
                openedAt,
                endedAt,
                openedSilent,
                holdingAtClose.Count == 0 ? null : holdingAtClose.Min(),
                release);
        }
    }
}
