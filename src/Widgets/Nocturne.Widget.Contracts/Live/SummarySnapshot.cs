using Nocturne.Core.Models.Widget;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>One successful read of the summary.</summary>
public sealed class SummarySnapshot
{
    private readonly TimeProvider _time;
    private readonly long _askedAt;

    internal SummarySnapshot(V4SummaryResponse summary, string rawJson, TimeProvider time, long askedAt)
    {
        Summary = summary;
        RawJson = rawJson;
        _time = time;
        _askedAt = askedAt;
    }

    /// <summary>The summary as the server sent it.</summary>
    public V4SummaryResponse Summary { get; }

    /// <summary>The body <see cref="Summary"/> was read from, unchanged.</summary>
    public string RawJson { get; }

    /// <summary>How long ago the summary was asked for. A value with no time of its own is this old.</summary>
    public TimeSpan Age => _time.GetElapsedTime(_askedAt);

    private long ServerNowMills => Summary.ServerMills + (long)Age.TotalMilliseconds;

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

/// <summary>The outcome of a read.</summary>
/// <param name="Latest">The newest summary since the start, which a failed read leaves in place. Null when there is none.</param>
/// <param name="Succeeded">Whether this read supplied <paramref name="Latest"/>.</param>
public sealed record SummaryRead(SummarySnapshot? Latest, bool Succeeded);
