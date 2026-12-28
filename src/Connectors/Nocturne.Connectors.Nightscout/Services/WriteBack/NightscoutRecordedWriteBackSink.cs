using System.Text.Json;
using System.Text.Json.Nodes;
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
/// before the edit and stores it during the send would undo the edit here while upstream holds it. Once
/// upstream accepts the edit they become earlier sends, which expire, except any upstream still holds
/// because the edit could not delete it: that one stays among the sends upstream may hold until the next
/// edit replaces it, so no pull of it, however late, undoes the edit.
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
    private readonly Dictionary<T, List<List<string>>> _replaced = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<T, List<string>> _stillHeld = new(ReferenceEqualityComparer.Instance);

    private readonly HashSet<T> _edits = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether <paramref name="item"/> goes as an edit, whose document may take fields from the one it replaces.</summary>
    protected bool IsEdit(T item) => _edits.Contains(item);

    /// <summary>The stored records <paramref name="item"/> goes upstream as, each with its documents.</summary>
    protected abstract IEnumerable<WriteBackSentRecord> SentRecords(T item);

    /// <summary>
    /// Gives <paramref name="payload"/> the fields <paramref name="uploaded"/> holds, those of the document it takes
    /// the place of that its record does not keep, so one only its uploader set is not lost. A value the edit sends
    /// wins; the payload writes a field the record has none of as null, which does not.
    /// </summary>
    protected static void KeepUploaderFields(JsonObject payload, IEnumerable<KeyValuePair<string, object>>? uploaded)
    {
        foreach (var (name, value) in uploaded ?? [])
            payload[name] ??= JsonSerializer.SerializeToNode(value);
    }

    /// <summary>Writes an edited record onto the copy upstream holds of it.</summary>
    /// <returns>Whether upstream accepted it.</returns>
    protected abstract Task<bool> SendEditAsync(NightscoutConnectorConfiguration config, T item, CancellationToken ct);

    /// <summary>
    /// Notes that <paramref name="item"/> takes the place of the upstream document of <paramref name="fingerprint"/>,
    /// one of those upstream holds the record as, and keeps it on the item's rows with the send about to go
    /// (<see cref="IWriteBackSends.RecordSendingAsync"/>). Each document noted this way is part of one send, as the
    /// two halves of a split meal are, once however many of them resolve to it.
    /// </summary>
    protected Task ReplacesAsync(T item, string fingerprint, CancellationToken ct) =>
        ReplacesAsync(item, sends =>
        {
            if (sends.Count == 0)
                sends.Add([]);
            if (!sends[0].Contains(fingerprint))
                sends[0].Add(fingerprint);
        }, ct);

    /// <summary>
    /// Notes that <paramref name="item"/> takes the place of the upstream documents of <paramref name="copies"/>, which
    /// upstream holds of the record apart from each other, each a send of its own, and keeps them as
    /// <see cref="ReplacesAsync(T, string, CancellationToken)"/> does.
    /// </summary>
    protected Task ReplacesCopiesAsync(T item, IEnumerable<string> copies, CancellationToken ct) =>
        ReplacesAsync(item, sends => sends.AddRange(copies.Distinct().Select(copy => new List<string> { copy })), ct);

    private async Task ReplacesAsync(T item, Action<List<List<string>>> note, CancellationToken ct)
    {
        if (!_replaced.TryGetValue(item, out var replaced))
            _replaced[item] = replaced = [];
        note(replaced);
        await sends.RecordSendingAsync([.. SentRecords(item, replaced)], ct);
    }

    /// <summary>
    /// Notes that upstream still holds the document of <paramref name="fingerprint"/> that <paramref name="item"/>
    /// replaced, as a delete of it failed, so it stays a send upstream may hold once the item is accepted.
    /// </summary>
    protected void StillHeld(T item, string fingerprint)
    {
        if (!_stillHeld.TryGetValue(item, out var held))
            _stillHeld[item] = held = [];
        held.Add(fingerprint);
    }

    private IEnumerable<WriteBackSentRecord> SentRecords(T item, List<List<string>>? replaced) =>
        SentRecords(item).Select(record => record with { Replaced = replaced is null ? null : WriteBackFingerprint.Replaced(replaced) });

    protected override async Task<IReadOnlyList<T>> PrepareAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> batch, CancellationToken ct)
    {
        await sends.RecordSendingAsync([.. batch.SelectMany(SentRecords)], ct);
        return batch;
    }

    protected sealed override async Task<bool> SendUpdatedAsync(
        NightscoutConnectorConfiguration config, T item, CancellationToken ct)
    {
        _edits.Add(item);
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
        var stillHeld = new List<WriteBackSentRecord[]>();
        foreach (var item in items)
        {
            _replaced.Remove(item, out var replaced);
            sent.AddRange(SentRecords(item, replaced));
            if (_stillHeld.Remove(item, out var held))
                stillHeld.AddRange(held.Select(document => SentRecords(item).Select(r => r with { Documents = [document] }).ToArray()));
        }

        await sends.RecordSentAsync(sent, ct);
        foreach (var records in stillHeld)
            await sends.RecordSendingAsync(records, ct);
    }
}
