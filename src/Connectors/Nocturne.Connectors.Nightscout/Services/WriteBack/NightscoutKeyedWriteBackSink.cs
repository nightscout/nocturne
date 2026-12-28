using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// A <see cref="NightscoutRecordedWriteBackSink{T}"/> of a collection whose documents go upstream under one key
/// each, which also removes the copies of the records a person deletes.
/// </summary>
/// <remarks>
/// A delete is sent for the documents <see cref="IWriteBackSentKeys.GetSentDocumentsAsync"/> answers. One that fails upstream is
/// not retried, so the copy stays there.
/// </remarks>
public abstract class NightscoutKeyedWriteBackSink<T>(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    IWriteBackSentKeys keys,
    ILogger logger)
    : NightscoutRecordedWriteBackSink<T>(httpClient, configLoader, circuitBreaker, tenant, keys, logger), IUpstreamDeletion<T>
    where T : ProcessableDocumentBase
{
    public Task<TResult> DeletingAsync<TResult>(
        IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted, CancellationToken ct = default) =>
        DeletingAsync(async () => await keys.GetSentDocumentsAsync(ids, ct), delete, deleted, ct);

    /// <summary>The key upstream holds <paramref name="item"/> under.</summary>
    protected virtual string? KeyOf(T item) => item.Id;

    /// <remarks>
    /// None for a record that was pulled or imported: an edit may have moved its original into the document it wrote, and
    /// whether a person or the system deleted the record is not known here.
    /// </remarks>
    protected override async Task<IReadOnlyCollection<SentDocument>> OwnDocumentsOfAsync(T sent, CancellationToken ct) =>
        KeyOf(sent) is { Length: > 0 } key && !await keys.IsHeldBeforeAsync(key, ct) ? OwnDocuments([key]) : [];

    protected override Task<bool> RemoveSentAsync(NightscoutConnectorConfiguration config, SentDocument document, CancellationToken ct) =>
        keys.RecordRemovalAsync(document.Id, () => base.RemoveSentAsync(config, document, ct), ct);
}
