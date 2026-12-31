using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// The sleep sessions the connector of <typeparamref name="TConfig"/> stored. They name it
/// (<see cref="ISleepSessionRepository.DeleteDataSourceAsync"/>), but the source purge does not read their table. One
/// stored before sessions named their connector cannot be told from an upload, so it is neither counted nor deleted.
/// </summary>
internal sealed class SleepSessionPurge<TConfig>(ISleepSessionRepository sleepSessions) : IConnectorDataPurge
{
    private static readonly ConnectorRegistrationAttribute Registration =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig));

    public string ConnectorName => Registration.ConnectorName;

    public async Task<IReadOnlyList<ConnectorRecordStats>> DescribeAsync(
        DateTime? since, DateTime last24Hours, CancellationToken ct) =>
        await sleepSessions.DescribeDataSourceAsync(Registration.DataSourceId, since, last24Hours, ct) is { } stats
            ? [new(nameof(SyncDataType.Sleep), stats.Count, stats.CountLast24Hours, stats.Latest, stats.Oldest)]
            : [];

    public async Task<IReadOnlyDictionary<string, long>> PurgeAsync(
        bool allowReimport, IAuditContext auditContext, DateTime? from, CancellationToken ct)
    {
        if (from is not null)
            throw new NotSupportedException("This connector's records are deleted whole.");

        var scope = $"data_source={Registration.DataSourceId}";
        var deleted = await sleepSessions.DeleteDataSourceAsync(Registration.DataSourceId, auditContext, scope, ct);
        if (allowReimport)
            await sleepSessions.AllowDataSourceReimportAsync(Registration.DataSourceId, auditContext, scope, ct);
        return deleted > 0
            ? new Dictionary<string, long> { [nameof(SyncDataType.Sleep)] = deleted }
            : new Dictionary<string, long>();
    }
}
