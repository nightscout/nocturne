using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// The food entries the connector of <typeparamref name="TConfig"/> stored
/// (<see cref="IConnectorFoodEntryRepository.PurgeSourceAsync"/>). The foods they added stay in the food list, since
/// food lines and favorites use them and an import finds them again.
/// </summary>
internal class ConnectorFoodEntryDataPurge<TConfig>(
    IConnectorFoodEntryRepository entries,
    IConnectorFoodEntryService entryService,
    ITenantOwnerResolver owners,
    ITenantAccessor tenant) : IConnectorDataPurge
{
    protected static readonly ConnectorRegistrationAttribute Registration =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig));

    public string ConnectorName => Registration.ConnectorName;

    public async Task<IReadOnlyList<ConnectorRecordStats>> DescribeAsync(
        DateTime? since, DateTime last24Hours, CancellationToken ct) =>
        await entries.DescribeSourceAsync(Registration.DataSourceId, since, last24Hours, ct) is { } stats
            ? [new(nameof(SyncDataType.Food), stats.Count, stats.CountLast24Hours, stats.Latest, stats.Oldest)]
            : [];

    public async Task<IReadOnlyDictionary<string, long>> PurgeAsync(
        bool allowReimport, IAuditContext auditContext, DateTime? from, CancellationToken ct)
    {
        await BeforePurgeAsync(allowReimport, ct);

        var deleted = await entryService.PurgeSourceAsync(
            await owners.GetOwnerSubjectIdAsync(tenant.TenantId, ct), Registration.DataSourceId, keepOut: !allowReimport, from, ct);
        return deleted > 0
            ? new Dictionary<string, long> { [nameof(SyncDataType.Food)] = deleted }
            : new Dictionary<string, long>();
    }

    /// <summary>Runs before the entries are erased.</summary>
    protected virtual Task BeforePurgeAsync(bool allowReimport, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// A scheduled sync of MyFitnessPal reads only its lookback, so the delete records how far back the entries it erases
/// go (<see cref="ConnectorReimport"/>).
/// </summary>
internal sealed class MyFitnessPalFoodEntryDataPurge(
    IConnectorFoodEntryRepository entries,
    IConnectorFoodEntryService entryService,
    IConnectorConfigurationRepository configurations,
    ITenantOwnerResolver owners,
    ITenantAccessor tenant)
    : ConnectorFoodEntryDataPurge<MyFitnessPalConnectorConfiguration>(entries, entryService, owners, tenant)
{
    private readonly IConnectorFoodEntryRepository _entries = entries;

    protected override async Task BeforePurgeAsync(bool allowReimport, CancellationToken ct)
    {
        var stamps = await configurations.GetResumeStateAsync(ConnectorName, ct);
        DateTime? Stamp(string key) => stamps.TryGetValue(key, out var at) ? at : null;

        var stored = await _entries.DescribeSourceAsync(Registration.DataSourceId, null, DateTime.UnixEpoch, ct);
        var from = TimeBounds.Earlier(
            stored?.Oldest,
            TimeBounds.Earlier(Stamp(ConnectorReimport.FromStamp), Stamp(ConnectorReimport.KeptOutFromStamp)));
        if (from is null)
            return;

        await configurations.SetResumeStateAsync(
            ConnectorName,
            new Dictionary<string, DateTime?>
            {
                [ConnectorReimport.FromStamp] = allowReimport ? from : null,
                [ConnectorReimport.KeptOutFromStamp] = allowReimport ? null : from,
            },
            ct);
    }
}
