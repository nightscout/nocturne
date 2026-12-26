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
    public async Task<AidConfigurationHistory> GetAsync(DateTime from, DateTime to, int limit, bool clamped, CancellationToken ct) =>
        (await ReadAsync(from, to, limit, clamped, ct)).History;

    /// <summary>The history of two windows, each as <see cref="GetAsync"/> gives it, and what differs between them.</summary>
    public async Task<AidConfigurationComparison> CompareAsync(
        (DateTime From, DateTime To) a, (DateTime From, DateTime To) b, int limit, bool clamped, CancellationToken ct)
    {
        var (first, before) = await ReadAsync(a.From, a.To, limit, clamped, ct);
        var (second, after) = await ReadAsync(b.From, b.To, limit, clamped, ct);
        return new AidConfigurationComparison(
            first, second, before is null || after is null ? null : AidConfigurationDiff.Between(before, after));
    }

    /// <returns>The history, and the last configuration known to have run in the window and not only before it.</returns>
    private async Task<(AidConfigurationHistory History, AidConfiguration? LastKnown)> ReadAsync(
        DateTime from, DateTime to, int limit, bool clamped, CancellationToken ct)
    {
        var now = RecordTime.AtMillisecond(time.GetUtcNow().UtcDateTime);
        if (to > now)
            to = now;
        if (clamped && from < now - ReportSpecRunner.ClampedHistory)
            from = now - ReportSpecRunner.ClampedHistory;
        if (from >= to)
            return (new AidConfigurationHistory(to.ToMills(), to.ToMills(), [], [], await history.AnyAsync(ct)), null);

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
        var entries = Entries(periods);
        var answer = new AidConfigurationHistory(
            from.ToMills(), to.ToMills(),
            entries.ConvertAll(e => AidConfigurationDto.From(e.Period, KnownUntil(e.Period, now), e.Changes)),
            unknown, entries.Count > 0 || await history.AnyAsync(ct));
        return (answer, entries.Count > 0 && (entries[^1].Period.Start >= from || KnownUntil(entries[^1].Period, now) > from)
            ? entries[^1].Period.Configuration
            : null);

        void AddUnknown(DateTime start, DateTime end)
        {
            if (start < from)
                start = from;
            if (end > start)
                unknown.Add(new UnknownAidConfiguration(start.ToMills(), end.ToMills()));
        }
    }

    private static List<(AidConfigurationPeriod Period, IReadOnlyList<AidConfigurationChange>? Changes)> Entries(
        IReadOnlyList<AidConfigurationPeriod> periods)
    {
        List<(AidConfigurationPeriod Period, IReadOnlyList<AidConfigurationChange>? Changes)> entries = [];
        foreach (var sent in periods)
        {
            var period = sent with { Configuration = AapsVocabulary.Read(sent.Configuration) };
            if (entries.Count == 0)
            {
                entries.Add((period, null));
                continue;
            }

            var last = entries[^1].Period;
            if (period.Configuration.Pump is null)
                period = period with { Configuration = period.Configuration with { Pump = last.Configuration.Pump } };
            var changes = AidConfigurationDiff.Between(last.Configuration, period.Configuration);
            if (changes.Count > 0)
                entries.Add((period, changes));
            else
                entries[^1] = (
                    last with { LastSeen = period.LastSeen, End = period.End, Configuration = period.Configuration },
                    entries[^1].Changes);
        }

        return entries;
    }

    private static DateTime KnownUntil(AidConfigurationPeriod period, DateTime now)
    {
        var end = period.End ?? now;
        return AidConfigurationPeriod.Joins(period.Source, period.LastSeen, end) ? end : period.LastSeen;
    }
}
