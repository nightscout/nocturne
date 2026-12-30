using Nocturne.Connectors.Glooko.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>A point of a V3 graph series with the time it ran.</summary>
/// <param name="Again">Whether another point of the series has the same raw start and ran an hour earlier.</param>
internal sealed record GlookoV3Span<T>(T Point, DateTime Start, DateTime? End, bool Again);

/// <summary>Reads the times of a V3 graph series (<see cref="GlookoRepeatedHour"/>).</summary>
internal sealed class GlookoV3Spans(GlookoTimeMapper timeMapper)
{
    private readonly GlookoRepeatedHour _repeatedHour = new(timeMapper);

    public IEnumerable<GlookoV3Span<T>> Place<T>(IReadOnlyList<T> series) where T : IGlookoV3Span
    {
        var starts = _repeatedHour.StartsOf([.. series.Select(point => new GlookoRepeatedHour.Reading(
            DateTimeOffset.FromUnixTimeSeconds(point.X).UtcDateTime, point is { Duration: > 0, Interpolated: false }))]);
        var firstStarts = series.Zip(starts).GroupBy(point => point.First.X).ToDictionary(same => same.Key, same => same.Min(point => point.Second));
        return series.Select((point, i) => new GlookoV3Span<T>(
            point, starts[i], point.Duration is > 0 and var seconds ? starts[i].AddSeconds(seconds) : null,
            starts[i] > firstStarts[point.X]));
    }
}
