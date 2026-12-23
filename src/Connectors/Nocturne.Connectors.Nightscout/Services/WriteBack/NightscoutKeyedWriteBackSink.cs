using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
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
/// A delete is sent for the keys <see cref="IWriteBackSentKeys.GetSentKeysAsync"/> answers, and removes the copies
/// upstream holds with one as their <c>identifier</c>, which write-back gives every document it creates. One held by
/// its <c>_id</c> alone is the original a migration imported or an app uploaded, which an edit wrote onto. A delete
/// that fails upstream is not retried, so the copy stays there.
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
    /// <summary>Whether a delete the collection offers reaches <paramref name="copy"/>.</summary>
    protected virtual bool CanRemove(UpstreamCopy copy) => true;

    public async Task<TResult> DeletingAsync<TResult>(
        IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted, CancellationToken ct = default)
    {
        IReadOnlySet<string> sent = new HashSet<string>();
        await LoggingFailureAsync(async () =>
        {
            if (!NightscoutPull.IsUnderWay && await ResolveIfReadyAsync(ct) is not null)
                sent = await keys.GetSentKeysAsync(ids, ct);
        }, ct);

        var result = await delete();
        if (sent.Count > 0 && deleted(result))
            // The delete stands by now, so its caller giving up must not keep it from being answered and announced.
            await LoggingFailureAsync(() => RemoveHeldAsync(sent, CancellationToken.None), CancellationToken.None);
        return result;
    }

    private async Task RemoveHeldAsync(IReadOnlySet<string> sent, CancellationToken ct)
    {
        foreach (var key in sent)
        {
            if (await ResolveIfReadyAsync(ct) is not { } config)
                return;

            var held = await FindHeldAsync(config, key, _ => false, ct) ?? [];
            foreach (var copy in held.Where(copy => LegacyIdCase.NamesUpstream(copy.Identifier, key)))
            {
                if (CanRemove(copy))
                    await RemoveAsync(config, copy, ct);
                else
                    logger.LogWarning(
                        "Nightscout holds {CopyId} under an id its {Endpoint} delete cannot reach, so it stays there", copy.Id, Endpoint);
            }
        }
    }

    private async Task LoggingFailureAsync(Func<Task> act, CancellationToken ct)
    {
        try
        {
            await act();
        }
        catch (Exception ex) when (ex is UnusableConnectorAddressException || ConnectorFaults.IsStoreFailure(ex, ct))
        {
            LogNotSent(ex, HttpMethod.Delete);
        }
    }
}
