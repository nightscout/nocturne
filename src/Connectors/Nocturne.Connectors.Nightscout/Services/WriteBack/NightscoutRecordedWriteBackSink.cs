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
/// accepted and the next is not, would otherwise apply Nocturne's own document as an upstream edit. Once
/// an edit has found the upstream documents it replaces, and before it is sent, they are kept as well
/// (<see cref="WriteBackFingerprint.Sending"/>), on a row that keeps nothing yet too: a pull that read one
/// before the edit and stores it during the send would undo the edit here while upstream holds it.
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
    private readonly Dictionary<T, List<string>> _replaced = new(ReferenceEqualityComparer.Instance);

    /// <summary>The stored records <paramref name="item"/> goes upstream as, each with its documents.</summary>
    protected abstract IEnumerable<WriteBackSentRecord> SentRecords(T item);

    /// <summary>Writes an edited record onto the copy upstream holds of it.</summary>
    /// <returns>Whether upstream accepted it.</returns>
    protected abstract Task<bool> SendEditAsync(NightscoutConnectorConfiguration config, T item, CancellationToken ct);

    /// <summary>
    /// Notes that <paramref name="item"/> takes the place of an upstream document of <paramref name="fingerprint"/>,
    /// and keeps it on the item's rows with the send about to go (<see cref="IWriteBackSends.RecordSendingAsync"/>).
    /// </summary>
    protected async Task ReplacesAsync(T item, string fingerprint, CancellationToken ct)
    {
        if (!_replaced.TryGetValue(item, out var replaced))
            _replaced[item] = replaced = [];
        if (!replaced.Contains(fingerprint))
            replaced.Add(fingerprint);
        await sends.RecordSendingAsync([.. SentRecords(item, replaced)], ct);
    }

    private IEnumerable<WriteBackSentRecord> SentRecords(T item, List<string>? replaced) =>
        SentRecords(item).Select(record => record with { Replaced = replaced is null ? null : WriteBackFingerprint.Stored(replaced) });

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
        if (await SendEditAsync(config, item, ct))
            return true;

        _replaced.Remove(item);
        return false;
    }

    protected override async Task AfterWrittenAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> items, CancellationToken ct)
    {
        var sent = new List<WriteBackSentRecord>(items.Count);
        foreach (var item in items)
        {
            _replaced.Remove(item, out var replaced);
            sent.AddRange(SentRecords(item, replaced));
        }

        await sends.RecordSentAsync(sent, ct);
    }
}
