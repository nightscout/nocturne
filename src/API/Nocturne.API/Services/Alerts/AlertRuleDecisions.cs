using System.Collections.Concurrent;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Per rule, the context the engine last evaluated it with, so a pass still running on facts it read
/// earlier does not drive a rule a pass that read later has already decided. Every pass, a write's and
/// the sweep's, takes its place in the read order (<see cref="BeginRead"/>) before it reads anything, so
/// every write an earlier pass was started for had committed before a later one read. A stale evaluation
/// is acceptable and a skipped one is not, so only a rule that a later pass has decided is skipped: a
/// rule a later pass never reached, never selected, or failed on is still evaluated.
/// </summary>
/// <remarks>
/// <see cref="AlertOrchestrator"/> reads and writes it inside the rule's
/// <see cref="AlertRuleEvaluationGate"/> section, which every pass over the rule takes, so a check and
/// the evaluation it allows are never split by another pass's decision.
/// <para>
/// In memory and per process: another process's decisions are not seen. One small entry
/// per rule evaluated since the process started, so its size is bounded by the rules evaluated; the
/// entry of a deleted rule stays until the process restarts, which costs a few dozen bytes per rule.
/// </para>
/// </remarks>
internal sealed class AlertRuleDecisions(TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<Guid, ContextStamp> _decided = new();
    private readonly Lock _reads = new();

    /// <summary>Orders the passes' reads against the decisions that follow them.</summary>
    private long _sequence;

    private DateTime _latestNow = DateTime.MinValue;

    /// <summary>
    /// Begins a pass's reads: its place in the read order, which its contexts carry,
    /// and the instant it reads the canonical stream as of. Handed out together, and the instant never earlier than one
    /// handed out before, so a later read never bounds its selection earlier than an earlier read,
    /// even across a wall-clock step back: a later read sees every reading an earlier one could.
    /// </summary>
    public ReadStart BeginRead()
    {
        lock (_reads)
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            now = TimeBounds.Later(_latestNow, now);
            _latestNow = now;
            return new ReadStart(++_sequence, now);
        }
    }

    /// <summary>The stamp of <paramref name="context"/>, built by the pass that began reading at <paramref name="readAt"/>.</summary>
    public static ContextStamp StampOf(SensorContext context, long readAt) =>
        new(context.LatestTimestamp, context.LatestValue, context.TrendRate, readAt);

    /// <summary>
    /// Whether a pass that began reading after <paramref name="stamp"/>'s has decided
    /// <paramref name="ruleId"/>, on a different reading or, for a pass that <paramref name="runsAgain"/>,
    /// on any. A different reading can be an older one, when the newer was deleted or edited back.
    /// </summary>
    /// <remarks>
    /// A write's pass on the same reading is not skipped: the later pass may have failed to read a fact
    /// this one read, and held the rule on it, and nothing evaluates that reading again. The sweep's next
    /// run evaluates the rule again, or waits for the next change the later pass recorded, so it yields
    /// rather than record a next change, or a close, from a fact changed since. Its own decisions are not
    /// recorded here: a write's pass that took its place first and read last can have the newer reading.
    /// </remarks>
    public bool DecidedByLater(Guid ruleId, ContextStamp stamp, bool runsAgain) =>
        _decided.TryGetValue(ruleId, out var decided)
        && decided.ReadAt > stamp.ReadAt
        && (runsAgain || !decided.SameReading(stamp));

    /// <summary>
    /// Records that the engine evaluated <paramref name="ruleId"/> with <paramref name="stamp"/>,
    /// unless a later read already decided it, whose record it must not move back.
    /// </summary>
    public void Decided(Guid ruleId, ContextStamp stamp) =>
        _decided.AddOrUpdate(ruleId, stamp, (_, current) => stamp.ReadAt >= current.ReadAt ? stamp : current);
}

/// <summary>A read's place in the read order and the instant it reads the canonical stream as of.</summary>
internal readonly record struct ReadStart(long Sequence, DateTime Now);

/// <summary>The reading a context measured and when the pass that built it began reading.</summary>
internal readonly record struct ContextStamp(DateTime? Timestamp, decimal? Value, decimal? TrendRate, long ReadAt)
{
    public bool SameReading(ContextStamp other) =>
        Timestamp == other.Timestamp && Value == other.Value && TrendRate == other.TrendRate;
}
