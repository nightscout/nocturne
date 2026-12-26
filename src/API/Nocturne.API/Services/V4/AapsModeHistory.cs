using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The spans the stored AAPS statuses of a tenant tell of, taken oldest first, for the time no stored span covers: the
/// loop modes, the pump suspensions and the time the loop was stopped.
/// </summary>
/// <remarks>
/// <para>A span starts at the first status that reports its state and ends at the first that reports another, so each
/// time is exact to the interval of the statuses. A status inside a stored span of the same line opens nothing, and a
/// span ends where the next stored one starts, so no stored span is overlapped. Nor does the status that opened a
/// stored one: the live fold starts that at the pump clock, which can be later than the date of the status, and a span
/// under its key would overwrite it. What is left before a stored span is dropped when it starts within
/// <see cref="DuplicateMatchingWindow.Width"/> of it, since the linker would take the stored one for its copy.</para>
/// <para>A stored span that a status opened can end before the statuses that report its state do, when a person set that
/// end. The state then opens again only after another one was reported, or after a silence.</para>
/// <para>A mode or a stopped loop ends at its last status when none repeats it within
/// <see cref="PumpSuspensionFold.Expiry"/>: a person who left AAPS, or whose phone was off, was in no known mode. A
/// suspension ends then as <see cref="PumpModeSpanClock"/> says. Only a mode and a suspension still reported at the end of
/// the history stay open, for the live fold to end.</para>
/// </remarks>
internal sealed class AapsModeHistory
{
    /// <summary>The prefix of the key of a stopped loop, followed by the id of the snapshot that starts it.</summary>
    public const string LoopStoppedPrefix = "aaps-loop-stopped:";

    private readonly Track _modes;
    private readonly Track _suspensions;
    private readonly Track _stops;
    private readonly DateTime _stopsThrough;
    private string? _aapsDevice;

    /// <param name="pumpModes">The stored <see cref="StateSpanCategory.PumpMode"/> spans.</param>
    /// <param name="loopSuspensions">The stored <see cref="StateSpanCategory.LoopSuspension"/> spans.</param>
    /// <param name="stopsThrough">Statuses after it tell of no stopped loop: from then on only the treatments do.</param>
    public AapsModeHistory(
        IReadOnlyCollection<StateSpan> pumpModes, IReadOnlyCollection<StateSpan> loopSuspensions, DateTime stopsThrough)
    {
        _stopsThrough = stopsThrough;
        _modes = new(StateSpanCategory.PumpMode, PumpModeSpanKeys.Prefix,
            pumpModes.Where(s => !PumpModeLines.IsSuspension(s.State)), EndOfSilentMode);
        _suspensions = new(StateSpanCategory.PumpMode, PumpSuspensionSpanKeys.StatusPrefix,
            pumpModes.Where(s => PumpModeLines.IsSuspension(s.State)), EndOfSilentSuspension);
        _stops = new(StateSpanCategory.LoopSuspension, LoopStoppedPrefix,
            loopSuspensions.Where(s => s.State != nameof(LoopSuspensionState.Running)), EndOfSilentMode);
    }

    /// <summary>The spans to add that have ended.</summary>
    public List<StateSpan> Ended { get; } = [];

    public void Take(PumpSnapshot snapshot)
    {
        var aaps = snapshot.PumpMode is null ? OrefClosedLoop.AapsModeOf(snapshot.PumpStatus) : null;
        if (aaps is not null)
            _aapsDevice = snapshot.Device;
        var report = PumpModeReport.Of(snapshot);
        // A status of another uploader is no AAPS mode, and the live fold already stored what it told of.
        var mode = aaps is null && !(report is { Unknown: true } && (snapshot.Device == _aapsDevice || snapshot.Device == _modes.OpenedBy))
            ? Said.Nothing
            : Said.State(report?.State?.ToString());

        _modes.Take(snapshot, mode, Ended);
        _suspensions.Take(snapshot, snapshot.SaysSuspended() switch
        {
            false => Said.State(null),
            true when aaps is not null => Said.State(nameof(PumpModeState.Suspended)),
            _ => Said.Nothing,
        }, Ended);
        if (snapshot.Timestamp <= _stopsThrough)
        {
            _stops.Take(snapshot, mode.Known
                ? Said.State(aaps == AapsRunningMode.LoopStopped ? nameof(LoopSuspensionState.Suspended) : null)
                : Said.Nothing, Ended);
        }
    }

    /// <summary>Ends the history at <paramref name="now"/>.</summary>
    /// <returns>The mode and the suspension still reported then, open.</returns>
    public IReadOnlyList<StateSpan> Finish(DateTime now)
    {
        _stops.EndAtLast(Ended);
        return [.. new[] { _modes.Finish(now, Ended), _suspensions.Finish(now, Ended) }.OfType<StateSpan>()];
    }

    private static DateTime EndOfSilentMode(Run run) => run.Last;

    private static DateTime EndOfSilentSuspension(Run run)
    {
        var limit = TimeBounds.Later(run.Start.Timestamp + PumpSuspensionFold.Expiry, run.Last);
        return run.FirstAfterLast is { } first ? TimeBounds.Earlier(first, limit) : limit;
    }

    /// <summary>What a status says of a track.</summary>
    private readonly record struct Said(bool Known, string? Value)
    {
        public static readonly Said Nothing = new(false, null);

        public static Said State(string? value) => new(true, value);
    }

    /// <summary>The statuses in a row that report one state.</summary>
    private sealed class Run(PumpSnapshot start, string state)
    {
        public PumpSnapshot Start { get; } = start;
        public string State { get; } = state;
        public DateTime Last { get; set; } = start.Timestamp;
        public DateTime? FirstAfterLast { get; set; }
    }

    private sealed class Track(
        StateSpanCategory category, string keyPrefix, IEnumerable<StateSpan> stored, Func<Run, DateTime> endOfSilence)
    {
        private readonly List<(DateTime Start, DateTime End, string? OpenedAs)> _stored =
        [
            .. stored.Select(s => (Start: s.StartTimestamp, End: s.EndTimestamp ?? DateTime.MaxValue,
                    OpenedAs: s.OriginalId?.StartsWith(keyPrefix, StringComparison.Ordinal) == true ? s.State : null))
                .Where(s => s.End > s.Start).OrderBy(s => s.Start),
        ];
        private readonly HashSet<string> _keys = [.. stored.Select(s => s.OriginalId).OfType<string>()];
        private int _next;
        private DateTime _coveredThrough = DateTime.MinValue;
        private Run? _run;
        private (string State, DateTime Last)? _toldByStored;

        /// <summary>The device whose status opened the run.</summary>
        public string? OpenedBy => _run?.Start.Device;

        public void Take(PumpSnapshot snapshot, Said said, List<StateSpan> ended)
        {
            var at = snapshot.Timestamp;
            EndAtSilence(at, ended);
            while (_next < _stored.Count && _stored[_next].Start <= at)
            {
                EndAtStored(ended);
                _coveredThrough = TimeBounds.Later(_coveredThrough, _stored[_next].End);
                _toldByStored = _stored[_next].OpenedAs is { } state ? (state, at) : null;
                _next++;
            }

            if (!said.Known)
            {
                if (_run is not null)
                    _run.FirstAfterLast ??= at;
                return;
            }

            _toldByStored = _toldByStored is { } told && told.State == said.Value && at - told.Last <= PumpSuspensionFold.Expiry
                ? (told.State, at)
                : null;
            if (_run is not null && _run.State != said.Value)
                End(at, ended);
            if (_run is not null)
                (_run.Last, _run.FirstAfterLast) = (at, null);
            else if (said.Value is not null && at >= _coveredThrough && _toldByStored is null
                && !_keys.Contains(keyPrefix + snapshot.Id))
                _run = new Run(snapshot, said.Value);
        }

        public StateSpan? Finish(DateTime now, List<StateSpan> ended)
        {
            EndAtSilence(now, ended);
            if (_next < _stored.Count)
                EndAtStored(ended);
            return _run is null ? null : SpanOf(_run, end: null);
        }

        public void EndAtLast(List<StateSpan> ended)
        {
            if (_run is not null)
                End(_run.Last, ended);
        }

        private void EndAtSilence(DateTime now, List<StateSpan> ended)
        {
            if (_run is null || now - _run.Last <= PumpSuspensionFold.Expiry)
                return;
            var end = endOfSilence(_run);
            if (_next < _stored.Count && _stored[_next].Start <= end)
                EndAtStored(ended);
            else
                End(end, ended, silent: true);
        }

        private void EndAtStored(List<StateSpan> ended)
        {
            var start = _stored[_next].Start;
            if (_run is not null && start - _run.Start.Timestamp > DuplicateMatchingWindow.Width)
                End(start, ended);
            _run = null;
        }

        private void End(DateTime end, List<StateSpan> ended, bool silent = false)
        {
            if (end > _run!.Start.Timestamp)
            {
                var span = SpanOf(_run, end);
                if (silent && PumpModeLines.IsSuspension(span.State) && category == StateSpanCategory.PumpMode)
                    span.MarkExpired();
                ended.Add(span);
            }

            _run = null;
        }

        private StateSpan SpanOf(Run run, DateTime? end) => new()
        {
            Category = category,
            State = run.State,
            StartTimestamp = run.Start.Timestamp,
            EndTimestamp = end,
            Source = run.Start.Device,
            OriginalId = keyPrefix + run.Start.Id,
            CreatedAt = run.Start.CreatedAt,
        };
    }
}
