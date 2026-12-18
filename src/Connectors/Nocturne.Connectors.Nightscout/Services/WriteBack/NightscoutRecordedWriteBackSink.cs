using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// A write-back sink whose records keep what upstream accepted of them.
/// </summary>
/// <remarks>
/// Once upstream accepts a record, the <see cref="WriteBackFingerprint"/> of each document it went as is
/// kept on its rows (<see cref="IWriteBackSends"/>), so the connector's pull tells its echo from an edit
/// made upstream. Before each send they are added to rows that already keep some, since upstream may hold
/// any of them from the moment it is sent: a pull before the stamp, or after one document of a record is
/// accepted and the next is not, would otherwise apply Nocturne's own document as an upstream edit. A row
/// that keeps none also takes the document its first edit replaced, as an earlier send: a pull may have
/// read that one before the edit.
/// </remarks>
public abstract class NightscoutRecordedWriteBackSink<T>(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    IWriteBackSends sends,
    ILogger logger)
    : NightscoutWriteBackSink<T>(httpClient, configLoader, circuitBreaker, tenant, logger)
    where T : ProcessableDocumentBase
{
    private readonly Dictionary<T, string> _replaced = new(ReferenceEqualityComparer.Instance);

    /// <summary>The stored records <paramref name="item"/> goes upstream as, each with its documents.</summary>
    protected abstract IEnumerable<WriteBackSentRecord> SentRecords(T item);

    /// <summary>Writes an edited record onto the copy upstream holds of it.</summary>
    /// <returns>Whether upstream accepted it.</returns>
    protected abstract Task<bool> SendEditAsync(NightscoutConnectorConfiguration config, T item, CancellationToken ct);

    /// <summary>Notes that <paramref name="item"/> takes the place of an upstream document of <paramref name="fingerprint"/>.</summary>
    protected void Replaces(T item, string fingerprint) => _replaced[item] = fingerprint;

    protected override async Task<IReadOnlyList<T>> PrepareAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> batch, CancellationToken ct)
    {
        await sends.RecordSendingAsync([.. batch.SelectMany(SentRecords)], ct);
        return batch;
    }

    protected sealed override async Task<bool> SendUpdatedAsync(
        NightscoutConnectorConfiguration config, T item, CancellationToken ct)
    {
        await sends.RecordSendingAsync([.. SentRecords(item)], ct);
        return await SendEditAsync(config, item, ct);
    }

    protected override async Task AfterWrittenAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> items, CancellationToken ct)
    {
        var sent = new List<WriteBackSentRecord>(items.Count);
        foreach (var item in items)
        {
            _replaced.Remove(item, out var replaced);
            sent.AddRange(SentRecords(item).Select(record => record with { Replaced = replaced }));
        }

        await sends.RecordSentAsync(sent, ct);
    }
}
