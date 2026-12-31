using Nocturne.Core.Models.Widget;
using Nocturne.Widget.Contracts.Helpers;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>One successful read of the summary.</summary>
public sealed class SummarySnapshot
{
    private readonly TimeProvider _time;
    private readonly long _askedAt;
    private readonly SummarySnapshot? _alarmRead;

    /// <param name="previous">The summary before this one over the same link, whose alarm stands in while this one's is unknown.</param>
    internal SummarySnapshot(
        V4SummaryResponse summary, string rawJson, TimeProvider time, long askedAt, SummarySnapshot? previous)
    {
        Summary = WithoutValuelessCurrent(summary);
        RawJson = rawJson;
        _time = time;
        _askedAt = askedAt;
        _alarmRead = summary.AlarmKnown ? this : previous?._alarmRead;
    }

    /// <summary>The summary as the server sent it, with no current reading when that one has no value.</summary>
    public V4SummaryResponse Summary { get; }

    /// <summary>The body <see cref="Summary"/> was read from, unchanged.</summary>
    public string RawJson { get; }

    /// <summary>How long ago the summary was asked for. A value with no time of its own is this old.</summary>
    public TimeSpan Age => _time.GetElapsedTime(_askedAt);

    /// <summary>
    /// The alarm to show, or null: the one of this summary while it is not silenced, or once its silence has run
    /// out on the server's clock. When the server could not
    /// say (<see cref="V4SummaryResponse.AlarmKnown"/>), the one it last sent over the same link, until that
    /// answer is stale (<see cref="TimeAgoHelper.IsStaleMilliseconds"/>), so that a failed read clears no alarm.
    /// </summary>
    public ShownAlarm? ShownAlarm
    {
        get
        {
            if (_alarmRead is not { Summary.Alarm: { } alarm } read
                || (alarm.IsSilenced && !(alarm.SilenceExpiresMills <= read.ServerNowMills)))
                return null;

            var held = read != this;
            var age = (long)read.Age.TotalMilliseconds;
            var stale = TimeAgoHelper.IsStaleMilliseconds(age);
            if (held && stale)
                return null;

            return new ShownAlarm(
                alarm,
                held || stale ? $"{alarm.Message} (Updated {TimeAgoHelper.FormatMilliseconds(age)})" : alarm.Message);
        }
    }

    /// <summary>
    /// A server from before <see cref="V4SummaryResponse.Current"/> left out a reading without a value sends it as 0,
    /// which would show as a low.
    /// </summary>
    private static V4SummaryResponse WithoutValuelessCurrent(V4SummaryResponse summary)
    {
        if (summary.Current is not { Sgv: > 0 })
            summary.Current = null;
        return summary;
    }

    /// <summary>The time now by the server's clock, in milliseconds since the Unix epoch.</summary>
    internal long ServerNowMills => Summary.ServerMills + (long)Age.TotalMilliseconds;

    /// <summary>
    /// How old a reading of this summary is now, in milliseconds: the age the server's clock gives it plus
    /// <see cref="Age"/>. It keeps growing while reads fail, and does not need the local clock to be right.
    /// </summary>
    public long AgeMillsOf(V4GlucoseReading reading) =>
        ServerNowMills - reading.Mills;

    /// <summary>
    /// The basal of this summary while it holds. Null after <see cref="V4BasalStatus.HoldsUntilMills"/>, and
    /// when the server sent none: the basal now is then unknown, not zero.
    /// </summary>
    public V4BasalStatus? HeldBasal => BasalHoldsForMills >= 0 ? Summary.Basal : null;

    /// <summary>How long the basal still holds, in milliseconds. Negative when it has ended, null when there is none.</summary>
    internal long? BasalHoldsForMills => Summary.Basal?.HoldsUntilMills - ServerNowMills;

    /// <summary>
    /// Whether the server answered no later than the end of the basal it sent, so that it can have a newer one
    /// after that end. A server that answered after the end has none.
    /// </summary>
    internal bool AnsweredBeforeBasalEnd => Summary.ServerMills <= Summary.Basal?.HoldsUntilMills;
}

/// <summary>An alarm a display shows.</summary>
/// <param name="Text">Its message, with the age of the answer when that is not the newest or is stale.</param>
public sealed record ShownAlarm(V4AlarmState Alarm, string Text);

/// <summary>The outcome of a read.</summary>
/// <param name="Latest">The newest summary since the start, which a failed read leaves in place. Null when there is none.</param>
/// <param name="Succeeded">Whether this read supplied <paramref name="Latest"/>.</param>
/// <param name="Refused">Whether the server refused this read to the account, so that no retry helps.</param>
public sealed record SummaryRead(SummarySnapshot? Latest, bool Succeeded, bool Refused = false);
