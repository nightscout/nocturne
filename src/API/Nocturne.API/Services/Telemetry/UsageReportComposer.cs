using System.Collections.Frozen;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Platform.Releases;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Telemetry;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Telemetry;

/// <param name="Report">The report to send.</param>
/// <param name="SettledThrough">The last UTC day whose page views the report holds, or that had none to hold.</param>
public sealed record ComposedUsageReport(UsageReport Report, DateOnly? SettledThrough);

/// <summary>Fills in a <see cref="UsageReport"/> from what the server already keeps.</summary>
public sealed class UsageReportComposer(
    IServiceProvider services,
    UsageReportStore store,
    ITenantRepository tenants,
    ITenantUsageReader usage,
    IPageViewCountStore pageViews,
    RunningRelease running,
    IOptions<BaseDomainOptions> baseDomain,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<UsageReportComposer> logger)
{
    internal const string AuditEndpoint = "service:usage-report";

    /// <summary>A server with more active tenants than this sends its base domain.</summary>
    internal const int DomainAboveTenants = 20;

    /// <summary>
    /// How long after its end a UTC day counts as whole: <see cref="PageViewCountFlusher"/> of every
    /// instance has stored the day's last views by then.
    /// </summary>
    internal static readonly TimeSpan DaySettles = TimeSpan.FromHours(1);

    /// <summary>The most days one report reads. More than fit in <see cref="UsageReport.MaxBytes"/> go with the next.</summary>
    private const int MaxDays = 31;

    private const int TenantPage = 500;

    /// <summary>The names <see cref="UsageReport.Uploaders"/> may hold: the uploader setup list, and OpenAPS.</summary>
    internal static readonly FrozenSet<string> KnownUploaders =
        DataSourceService.UploaderApps().Select(a => a.Id).Append(DataSources.OpenAps).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The report as of now, or null on a server whose only active tenants are demo tenants.</summary>
    /// <remarks>
    /// Reading every tenant takes time, in which an administrator can use the switch. The settled day is
    /// read after the switch, so a report that finds tracking on knows of the opt-in that turned it on,
    /// and the switch is read once more at the end, so an opt-out empties a report under way.
    /// </remarks>
    public async Task<ComposedUsageReport?> ComposeAsync(CancellationToken ct)
    {
        var all = await tenants.ListAsync(activeOnly: true, ct);
        var active = all.Where(t => !t.IsDemo).ToList();
        if (active.Count == 0 && all.Count > 0)
            return null;

        var tracking = await store.IsTrackingOnAsync(ct);
        var (state, _) = await store.GetOrCreateAsync(ct);
        var alwaysSent = new UsageReport
        {
            Id = state.ServerId,
            Version = running.Version,
            ActiveTenants = active.Count,
            Domain = active.Count > DomainAboveTenants ? baseDomain.Value.SplitHostPort().Host?.ToLowerInvariant() : null,
        };
        if (!tracking)
            return new ComposedUsageReport(alwaysSent, null);

        var report = alwaysSent with
        {
            InstallType = InstallType.Of(configuration),
            Connectors = await ConnectorsAsync(ct),
            Uploaders = await UploadersAsync(active, ct),
        };

        var tracked = await WithPageViewsAsync(report, state.PageViewsSettledThrough, ct);
        return await store.IsTrackingOnAsync(ct) ? tracked : new ComposedUsageReport(alwaysSent, null);
    }

    private async Task<ComposedUsageReport> WithPageViewsAsync(UsageReport report, DateOnly settledThrough, CancellationToken ct)
    {
        var first = settledThrough.AddDays(1);
        var lastWhole = DateOnly.FromDateTime((time.GetUtcNow() - DaySettles).UtcDateTime).AddDays(-1);
        var last = first.AddDays(MaxDays - 1) < lastWhole ? first.AddDays(MaxDays - 1) : lastWhole;
        if (last < first)
            return new ComposedUsageReport(report with { PageViews = [] }, null);

        var counts = (await pageViews.ReadAsync(first, last, ct))
            .Where(c => PageRouteIds.All.Contains(c.RouteId))
            .ToList();
        var (withPages, through) = report.WithPageViews(counts);
        return new ComposedUsageReport(
            withPages, withPages.PageViews!.Count == counts.Count ? last : through);
    }

    private async Task<IReadOnlyDictionary<string, int>> ConnectorsAsync(CancellationToken ct)
    {
        var perTenant = new List<IEnumerable<string>>();
        IReadOnlyList<TenantUsage> page;
        do
        {
            page = await usage.ReadAsync(null, perTenant.Count, TenantPage, _ => TimeSpan.FromDays(1), ct);
            perTenant.AddRange(page.Select(t => t.IsActive
                ? t.Connectors.Where(c => c.Enabled)
                    .Select(c => ConnectorMetadataService.GetByConnectorId(c.Type)?.ConnectorId)
                    .OfType<string>()
                : []));
        } while (page.Count == TenantPage);

        return TenantsPerName(perTenant);
    }

    private async Task<IReadOnlyDictionary<string, int>> UploadersAsync(IReadOnlyList<TenantRecord> active, CancellationToken ct)
    {
        var perTenant = new List<IEnumerable<string>>();
        foreach (var tenant in active)
        {
            try
            {
                perTenant.Add(await UploadersOfAsync(tenant, ct));
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger.LogDebug(ex, "The usage report counts no uploaders for tenant {TenantId}", tenant.Id);
            }
        }

        return TenantsPerName(perTenant);
    }

    private async Task<IReadOnlyList<string>> UploadersOfAsync(TenantRecord tenant, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-DataSourceService.DiscoveryWindowDays);
        await using var scope = TenantJobScope.Open(
            services,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo),
            AuditEndpoint);
        var data = scope.ServiceProvider.GetRequiredService<ISourceOwnedDataReader>();
        var buckets = await data.WriterBucketsAsync(since, now.AddHours(-24), shownOnly: false, ct);
        var androidAps = (await data.ApsSnapshotDevicesAsync(since, ct))
            .Where(d => DataSourceService.IsAndroidAps(d.AidAlgorithm))
            .Select(d => d.Device)
            .ToHashSet();
        return [.. buckets.Select(b => UploaderOf(b, androidAps)).OfType<string>()];
    }

    /// <summary>
    /// The known app that uploaded <paramref name="bucket"/>'s rows, or null. A connector and an import
    /// copy rows whose device names an app that uploads elsewhere, so theirs name none.
    /// </summary>
    internal static string? UploaderOf(WriterBucket bucket, IReadOnlySet<string> androidApsDevices)
    {
        if (DataSources.IsConnector(bucket.DataSource)
            || (bucket.DataSource is not null && DataSources.RelayConnectors.Contains(bucket.DataSource)))
            return null;

        return new[] { bucket.DataSource, DataSourceService.DescribeStream(bucket.DataSource, bucket.Device, androidApsDevices).SourceType }
            .Select(name => name?.ToLowerInvariant())
            .FirstOrDefault(name => name is not null && KnownUploaders.Contains(name));
    }

    private static SortedDictionary<string, int> TenantsPerName(IEnumerable<IEnumerable<string>> namesPerTenant) =>
        new(namesPerTenant.SelectMany(names => names.Distinct()).CountBy(name => name).ToDictionary(), StringComparer.Ordinal);
}
