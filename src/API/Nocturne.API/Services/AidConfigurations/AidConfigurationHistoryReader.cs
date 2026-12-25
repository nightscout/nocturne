using Nocturne.API.Models.Responses;
using Nocturne.API.Reports;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.AidConfigurations;

/// <summary>Reads the configuration history with the stretches in which nothing says what ran.</summary>
public sealed class AidConfigurationHistoryReader(
    IAidConfigurationRepository history, ICategoryReadContext reader, TimeProvider time)
{
    /// <summary>
    /// How long after its last device status a configuration still counts as known. AAPS 3.4 repeats it about every
    /// hour while it uploads, so a day covers a phone that is off for a night. A settings document counts until the
    /// next one, since the app writes it only when something changes.
    /// </summary>
    internal static readonly TimeSpan KnownAfterStatus = TimeSpan.FromDays(1);

    /// <remarks>
    /// The window is cut to what is answered: to now, to the hours a history-limited caller may read, and to the
    /// oldest period returned when there are more than <paramref name="limit"/>.
    /// </remarks>
    public async Task<AidConfigurationHistory> GetAsync(DateTime from, DateTime to, int limit, CancellationToken ct)
    {
        var now = RecordTime.AtMillisecond(time.GetUtcNow().UtcDateTime);
        if (to > now)
            to = now;
        if (reader.IsHistoryClamped && from < now - ReportSpecRunner.ClampedHistory)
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
            from.ToMills(), to.ToMills(), [.. periods.Select(p => AidConfigurationDto.From(p, KnownUntil(p, now)))], unknown);

        void AddUnknown(DateTime start, DateTime end)
        {
            if (start < from)
                start = from;
            if (end > start)
                unknown.Add(new UnknownAidConfiguration(start.ToMills(), end.ToMills()));
        }
    }

    private static DateTime KnownUntil(AidConfigurationPeriod period, DateTime now)
    {
        var end = period.End ?? now;
        return period.Source == AidConfigurationSource.DeviceStatus && end - period.LastSeen > KnownAfterStatus
            ? period.LastSeen
            : end;
    }
}
