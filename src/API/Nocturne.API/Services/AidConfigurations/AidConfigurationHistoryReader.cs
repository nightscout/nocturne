using Nocturne.API.Models.Responses;
using Nocturne.API.Reports;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.AidConfigurations;

/// <summary>Reads the configuration history with the stretches in which nothing says what ran.</summary>
public sealed class AidConfigurationHistoryReader(IAidConfigurationRepository history, TimeProvider time)
{
    /// <remarks>
    /// The window is cut to what is answered: to now, to the last 24 hours for a <paramref name="clamped"/> caller, to
    /// whom the rest is hidden and not unknown, and to the oldest period read when there are more than
    /// <paramref name="limit"/>. A configuration that ran on both sides of a silence is one entry.
    /// </remarks>
    public async Task<AidConfigurationHistory> GetAsync(DateTime from, DateTime to, int limit, bool clamped, CancellationToken ct)
    {
        var now = RecordTime.AtMillisecond(time.GetUtcNow().UtcDateTime);
        if (to > now)
            to = now;
        if (clamped && from < now - ReportSpecRunner.ClampedHistory)
            from = now - ReportSpecRunner.ClampedHistory;
        if (from >= to)
            return new AidConfigurationHistory(to.ToMills(), to.ToMills(), [], []);

        var periods = await history.GetOverlappingAsync(from, to, limit + 1, ct);
        if (periods.Count > limit)
        {
            periods = [.. periods.Skip(periods.Count - limit)];
            from = periods.Count > 0 && periods[0].Start > from ? periods[0].Start : from;
        }

        List<UnknownAidConfiguration> unknown = [];
        var known = from;
        foreach (var period in periods)
        {
            AddUnknown(known, period.Start);
            known = KnownUntil(period, now);
        }

        AddUnknown(known, to);
        return new AidConfigurationHistory(
            from.ToMills(), to.ToMills(), Changes(periods, now), unknown);

        void AddUnknown(DateTime start, DateTime end)
        {
            if (start < from)
                start = from;
            if (end > start)
                unknown.Add(new UnknownAidConfiguration(start.ToMills(), end.ToMills()));
        }
    }

    private static List<AidConfigurationDto> Changes(IReadOnlyList<AidConfigurationPeriod> periods, DateTime now)
    {
        List<AidConfigurationPeriod> changes = [];
        foreach (var period in periods)
        {
            if (changes.Count > 0 && changes[^1].Configuration.Equals(period.Configuration))
                changes[^1] = changes[^1] with { LastSeen = period.LastSeen, End = period.End };
            else
                changes.Add(period);
        }

        return changes.ConvertAll(change => AidConfigurationDto.From(change, KnownUntil(change, now)));
    }

    private static DateTime KnownUntil(AidConfigurationPeriod period, DateTime now)
    {
        var end = period.End ?? now;
        return AidConfigurationPeriod.Joins(period.Source, period.LastSeen, end) ? end : period.LastSeen;
    }
}
