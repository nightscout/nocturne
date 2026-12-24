using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using ComboBolusTypes = Nocturne.Core.Constants.TreatmentTypes;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The resume-state key of the last try to read the Combo Boluses again. One the store always refuses keeps
    ///     <see cref="ConnectorResumeStateKeys.ComboBolusHistory"/> unset, and every sync would read them all.
    /// </summary>
    private const string ComboBolusHistoryAttempt = "ComboBolusHistoryAttempt";

    /// <summary>
    ///     Reads every Combo Bolus of the source again, once, and publishes it under the recent publish's rule, which
    ///     writes those stored without their extended part. A source with nothing stored yet is only marked: its first
    ///     sync reads all of them. A read that fails does not fail the sync, and is tried again after
    ///     <see cref="FullReconcileEvery"/>.
    /// </summary>
    /// <returns>How many treatments were written.</returns>
    private async Task<PagedCrawlOutcome> ReadComboBolusesOnceAsync(
        SyncRequest request, DateTime? floor, TConfig config, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        if (Publisher is not { IsAvailable: true }
            || await ResumeStampAsync(ConnectorResumeStateKeys.ComboBolusHistory, cancellationToken) is not null
            || (await ResumeStampAsync(ComboBolusHistoryAttempt, cancellationToken) is { } tried && tried <= now && now - tried < FullReconcileEvery))
            return new PagedCrawlOutcome(0, true);

        var written = 0;
        var refused = false;
        if (request.Resume.Point(ResumeFamily.Treatments) is not null)
        {
            await SetResumeStampAsync(ComboBolusHistoryAttempt, now, cancellationToken);
            try
            {
                var reader = new NightscoutDocumentReader<Treatment>();
                const string operation = "FetchComboBoluses";
                await foreach (var page in FetchCreatedAtPagesAsync<Treatment>(
                    floor, null, "treatments", t => t.CreatedAt, operation, cancellationToken,
                    served => CountUnreadable(served, operation), reader: reader,
                    find: FindAny("eventType", [ComboBolusTypes.ComboBolus])))
                {
                    List<Treatment> combos =
                        [.. page.Where(t => ExtendedBolusPart.IsComboBolus(t.EventType) && t.Id is { Length: > 0 } && reader.Applies(t))];
                    combos.ForEach(StampSource);
                    var published = await PublishRecentAsync(combos, config, cancellationToken);
                    written += published.Count;
                    refused |= !published.Success;
                }
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Reading the Combo Boluses again failed; trying again later", ConnectorSource);
                return new PagedCrawlOutcome(written, true);
            }
        }

        if (refused)
            return new PagedCrawlOutcome(written, true);

        await SetResumeStampsAsync(
            new Dictionary<string, DateTime?>
            {
                [ConnectorResumeStateKeys.ComboBolusHistory] = now,
                [ComboBolusHistoryAttempt] = null,
            },
            cancellationToken);
        return new PagedCrawlOutcome(written, true);
    }
}
