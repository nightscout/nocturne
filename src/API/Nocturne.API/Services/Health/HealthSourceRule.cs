using Nocturne.API.Models;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Health;

/// <summary>Applies the <see cref="HealthSourceOrder"/> of the tenant to its local days.</summary>
/// <remarks>
/// The owner of a day depends on the whole day, on the tenant's zone and on the choice in its settings. A share can read
/// neither the zone nor the settings, and a reader limited to recent history sees only a part of the day, so the caller's
/// own scope could name another owner than the tenant sees. Each read runs in a scope that reads as no one, and gives back
/// when a source is hidden, or the name and the newest time of each source, never a record.
/// </remarks>
public interface IHealthSourceRule
{
    /// <summary>
    /// When each source of <paramref name="metric"/> is hidden, for a read of the records from <paramref name="from"/> to
    /// <paramref name="to"/>; null leaves that side open.
    /// </summary>
    Task<HiddenSourceSpans> HiddenAsync(HealthMetric metric, DateTime? from, DateTime? to, CancellationToken ct = default);

    /// <summary>
    /// The sources of <paramref name="metric"/> in the order a day prefers them. The caller gets those
    /// whose newest record they see.
    /// </summary>
    Task<HealthSourceList> ListAsync(HealthMetric metric, CancellationToken ct = default);
}

/// <inheritdoc cref="IHealthSourceRule"/>
internal sealed class HealthSourceRule(IServiceProvider services, ITenantAccessor tenants) : IHealthSourceRule
{
    private const string Actor = "health:sources";

    public async Task<HiddenSourceSpans> HiddenAsync(
        HealthMetric metric, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await using var scope = TenantJobScope.Open(services, tenants.Context, Actor);
        var repository = scope.ServiceProvider.GetRequiredService<IHealthSourceRepository>();
        var extents = await repository.GetExtentsAsync(metric, ct);
        if (extents.Count < 2)
            return HiddenSourceSpans.None;

        var zone = (await scope.ServiceProvider.GetRequiredService<TenantClockResolver>().ResolveAsync(ct)).Zone ?? TimeZoneInfo.Utc;
        var starts = SharedDays(extents, from, to, zone);
        if (starts.Count < 2)
            return HiddenSourceSpans.None;

        var sent = await repository.GetDaysAsync(metric, [.. extents.Select(e => e.DataSource)], starts, ct);
        var chosen = await ReadChoiceAsync(scope.ServiceProvider, metric, ct);
        return HiddenSourceSpans.Of(starts, sent, new HealthSourceOrder(chosen));
    }

    public async Task<HealthSourceList> ListAsync(HealthMetric metric, CancellationToken ct = default)
    {
        await using var scope = TenantJobScope.Open(services, tenants.Context, Actor);
        var repository = scope.ServiceProvider.GetRequiredService<IHealthSourceRepository>();
        var order = new HealthSourceOrder(await ReadChoiceAsync(scope.ServiceProvider, metric, ct));

        var extents = (await repository.GetExtentsAsync(metric, ct)).OrderBy(e => e.DataSource, order).ToList();
        var asCaller = services.GetRequiredService<IHealthSourceRepository>();

        var shown = new List<HealthSourceItem>();
        var preferredFound = false;
        foreach (var extent in extents)
        {
            var counts = (await repository.GetDaysAsync(metric, [extent.DataSource], [extent.Oldest, After(extent.Newest)], ct))
                .Any(day => day.CanOwn);
            var preferred = counts && !preferredFound;
            preferredFound |= counts;
            if ((await asCaller.GetDaysAsync(metric, [extent.DataSource], [extent.Newest, After(extent.Newest)], ct)).Count == 0)
                continue;

            shown.Add(new HealthSourceItem
            {
                DataSource = extent.DataSource,
                Newest = extent.Newest,
                Counts = counts,
                IsPreferred = preferred,
                IsChosen = order.IsChosen(extent.DataSource),
            });
        }

        return new HealthSourceList { Chosen = order.Chosen, Sources = shown, LeavesOutOlder = shown.Count < extents.Count };

        static DateTime After(DateTime time) => time.AddMilliseconds(1);
    }

    private static async Task<string?> ReadChoiceAsync(IServiceProvider scope, HealthMetric metric, CancellationToken ct)
    {
        var settings = await scope.GetRequiredService<IUISettingsService>()
            .GetSectionAsync<DataQualitySettings>(UISettingsSections.DataQuality, ct);
        var chosen = settings?.HealthSources;
        return metric switch
        {
            HealthMetric.Steps => chosen?.Steps,
            HealthMetric.HeartRate => chosen?.HeartRate,
            _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, null),
        };
    }

    /// <summary>
    /// The start of each local day of the read that two sources can share, and the end of the last: the days from the
    /// second source's first record to the second last source's last one.
    /// </summary>
    internal static IReadOnlyList<DateTime> SharedDays(
        IReadOnlyList<HealthSourceExtent> extents, DateTime? from, DateTime? to, TimeZoneInfo zone)
    {
        DateOnly DayOf(DateTime time) => LocalSlotBinning.LocalDay(time.ToMills(), zone);

        var first = DayOf(extents.Select(e => e.Oldest).Order().ElementAt(1));
        var last = DayOf(extents.Select(e => e.Newest).OrderDescending().ElementAt(1));
        if (from is { } lower && DayOf(lower) is var fromDay && fromDay > first)
            first = fromDay;
        if (to is { } upper && DayOf(upper) is var toDay && toDay < last)
            last = toDay;

        var starts = new List<DateTime>();
        for (var day = first.DayNumber; day <= last.DayNumber + 1 && last >= first; day++)
            starts.Add(LocalSlotBinning.DayStartMills(DateOnly.FromDayNumber(day), zone).ToUtcDateTime());
        return starts;
    }
}
