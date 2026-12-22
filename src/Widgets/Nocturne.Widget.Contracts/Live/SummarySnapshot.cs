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

    /// <summary>
    /// How old a reading of this summary is now, in milliseconds: the age the server's clock gives it plus
    /// <see cref="Age"/>. It keeps growing while reads fail, and does not need the local clock to be right.
    /// </summary>
    public long AgeMillsOf(V4GlucoseReading reading) =>
        Summary.ServerMills - reading.Mills + (long)Age.TotalMilliseconds;
}

/// <summary>The outcome of a read.</summary>
/// <param name="Latest">The newest summary since the start, which a failed read leaves in place. Null when there is none.</param>
/// <param name="Succeeded">Whether this read supplied <paramref name="Latest"/>.</param>
public sealed record SummaryRead(SummarySnapshot? Latest, bool Succeeded);
