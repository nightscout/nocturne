using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tidepool.Services;

public partial class TidepoolConnectorService
{
    /// <summary>How many finger sticks are written at a time, so that a long history that stops goes on where it was.</summary>
    internal const int FingerStickBatch = 500;

    private Task<DateTime?> FingerStickHistoryReadAsync(CancellationToken cancellationToken) =>
        LookBackStampAsync(TidepoolConstants.FingerStickHistoryReadStamp, cancellationToken);

    /// <summary>
    ///     Reads the finger sticks from their resume point. Until <see cref="SyncFingerStickLookBackAsync"/> has read the
    ///     whole account, a scheduled run leaves everything older than <see cref="BaseConnectorService{TConfig}.LiveSpan"/> to it.
    /// </summary>
    private async Task SyncFingerSticksAsync(TypeSync sync, SyncRequest request, CancellationToken cancellationToken)
    {
        var from = GaplessWindowStart(request, ResumeOf(SyncDataType.ManualBG));
        if (request.Resume.Scheduled)
        {
            var lastRead = await LookBackStampAsync(TidepoolConstants.LookBackReadStamp(SyncDataType.ManualBG), cancellationToken);
            from = await FingerStickHistoryReadAsync(cancellationToken) is null
                ? Clock.GetUtcNow().UtcDateTime - LiveSpan
                : TreatmentResumePoint(request, sync.Config, SyncDataType.ManualBG, lastRead);
        }

        await ReadFingerSticksAsync(sync, from, request.To, cancellationToken);
    }

    /// <summary>
    ///     Reads the finger sticks of the look-back, as <see cref="SyncScheduledTreatmentsAsync"/> reads the treatments,
    ///     and once those of the whole account.
    /// </summary>
    /// <remarks>
    ///     Finger sticks were once stored as sensor readings. Only Tidepool can tell which readings those are, so
    ///     the read of the whole account turns them into checks, also when the finger sticks are switched off: they
    ///     count in averages and time in range until then. It stores no other stick from before
    ///     <see cref="BaseConnectorService{TConfig}.FirstSyncStart"/>, and none at all when they are switched off.
    /// </remarks>
    private async Task SyncFingerStickLookBackAsync(TypeSync sync, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var lookBackStamp = TidepoolConstants.LookBackReadStamp(SyncDataType.ManualBG);
        if (await FingerStickHistoryReadAsync(cancellationToken) is null)
        {
            if (!await LookBackIsDueAsync(
                    TidepoolConstants.FingerStickHistoryAttemptStamp, null, TidepoolConstants.LookBackInterval, now, cancellationToken))
                return;

            await RecordLookBackAsync([TidepoolConstants.FingerStickHistoryAttemptStamp], now, cancellationToken);
            if (await ReadFingerSticksAsync(sync, null, null, cancellationToken, isHistory: true))
                await RecordLookBackAsync(
                    sync.ActiveTypes.Contains(SyncDataType.ManualBG)
                        ? [TidepoolConstants.FingerStickHistoryReadStamp, lookBackStamp]
                        : [TidepoolConstants.FingerStickHistoryReadStamp],
                    now, cancellationToken);
        }
        else if (sync.ActiveTypes.Contains(SyncDataType.ManualBG)
            && await LookBackIsDueAsync(
                SyncDataType.ManualBG, await LookBackStampAsync(lookBackStamp, cancellationToken), now, cancellationToken))
        {
            await RecordLookBackAsync([TidepoolConstants.LookBackAttemptStamp(SyncDataType.ManualBG)], now, cancellationToken);
            if (await ReadFingerSticksAsync(sync, now - TidepoolConstants.LookBack, null, cancellationToken))
                await RecordLookBackAsync([lookBackStamp], now, cancellationToken);
        }
    }

    /// <summary>Reads the finger sticks of a range and publishes them.</summary>
    /// <returns>Whether they were read and saved.</returns>
    /// <remarks>
    ///     The answer reaches beyond the range, so that a copy at its edge has its original beside it: otherwise one
    ///     read would store what the next one deletes.
    /// </remarks>
    private async Task<bool> ReadFingerSticksAsync(
        TypeSync sync, DateTime? from, DateTime? to, CancellationToken cancellationToken, bool isHistory = false)
    {
        var margin = 2 * LinkedSticks.Window;
        var (answer, refusal, failure) = await FetchDataAsync<TidepoolBgValue[]>(
            sync.Config, sync.Session, TidepoolConstants.DataTypes.Smbg, from - margin, to + margin, cancellationToken);
        if (answer is null)
        {
            RecordFetchFailure(sync.Result, SyncDataType.ManualBG, sync.ActiveTypes, refusal, failure);
            return false;
        }

        if (Publisher is not { IsAvailable: true } publisher)
            return await SaveFingerSticksAsync(sync, [.. _fingerStickMapper.Map(answer).Select(stick => stick.Check)], isHistory, cancellationToken);

        var sticks = _fingerStickMapper.Map(answer);
        HashSet<string> readings = new(StringComparer.Ordinal);
        HashSet<string> deletedByPerson = new(StringComparer.Ordinal);
        foreach (var batch in sticks.Select(stick => stick.Check.LegacyId!).Chunk(FingerStickBatch))
        {
            var held = await publisher.Glucose.GetHeldSensorGlucoseIdsAsync(batch, cancellationToken);
            readings.UnionWith(held.Held.Except(held.DeletedByUser));
            deletedByPerson.UnionWith(held.DeletedByUser);
        }

        var firstNew = isHistory ? FirstSyncStart(sync.Config) : null;
        var isOn = sync.ActiveTypes.Contains(SyncDataType.ManualBG);

        // Before the copies are looked for: a stick that is not to be stored must not hide one that is.
        sticks.RemoveAll(stick => deletedByPerson.Contains(stick.Check.LegacyId!)
            || !(readings.Contains(stick.Check.LegacyId!) || (isOn && !(stick.Check.Timestamp < firstNew))));
        var copies = LinkedSticks.CopiesIn(sticks);
        var inRange = sticks
            .Where(stick => !(stick.Check.Timestamp < from?.ToUniversalTime()) && !(stick.Check.Timestamp > to?.ToUniversalTime()))
            .ToList();
        var chosen = inRange.Concat(inRange.Where(copies.ContainsKey).Select(copy => copies[copy]))
            .Distinct()
            .OrderBy(stick => stick.Check.Timestamp)
            .ToList();
        if (chosen.Count == 0)
            return await SaveFingerSticksAsync(sync, [], isHistory, cancellationToken);

        // Newest first, so what a person looks at now is right first.
        foreach (var batch in Enumerable.Reverse(chosen).Chunk(FingerStickBatch))
        {
            if (!await SaveFingerSticksAsync(
                    sync, [.. batch.Where(stick => !copies.ContainsKey(stick)).Select(stick => stick.Check)], isHistory, cancellationToken))
                return false;

            // After the publish, so that a stick is never missing.
            var liveFrom = Clock.GetUtcNow().UtcDateTime - LiveSpan;
            foreach (var part in batch.Where(stick => readings.Contains(stick.Check.LegacyId!)).GroupBy(stick => stick.Check.Timestamp >= liveFrom))
                await publisher.Glucose.DeleteSensorGlucoseAsync(
                    ConnectorSource, IdsOf(part), part.Key ? WriteOrigin.Live : WriteOrigin.Backfill, cancellationToken);
            if (batch.Any(copies.ContainsKey))
                await publisher.Treatments.WithdrawTreatmentsAsync(
                    SyncDataType.ManualBG, ConnectorSource, IdsOf(batch.Where(copies.ContainsKey)), cancellationToken);
        }

        return true;

        static HashSet<string> IdsOf(IEnumerable<FingerStick> sticks) =>
            sticks.Select(stick => stick.Check.LegacyId!).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    ///     Publishes <paramref name="checks"/>. Those of a history older than <see cref="BaseConnectorService{TConfig}.LiveSpan"/>
    ///     are written as a backfill, so years of them are neither broadcast nor written back to Nightscout one by one.
    /// </summary>
    private async Task<bool> SaveFingerSticksAsync(
        TypeSync sync, List<BGCheck> checks, bool isHistory, CancellationToken cancellationToken)
    {
        var liveFrom = Clock.GetUtcNow().UtcDateTime - LiveSpan;
        var older = isHistory ? checks.Where(check => check.Timestamp < liveFrom).ToList() : [];
        var recent = checks.Except(older).ToList();
        return await SaveAsync(recent, null) && (older.Count == 0 || await SaveAsync(older, WriteOrigin.Backfill));

        async Task<bool> SaveAsync(List<BGCheck> batch, WriteOrigin? origin)
        {
            if (sync.ActiveTypes.Contains(SyncDataType.ManualBG))
                return await PublishRecordTypeAsync(sync.Result, sync.ActiveTypes, batch, sync.Config, cancellationToken, origin: origin)
                       || batch.Count == 0;

            return batch.Count == 0 || await PublishByRouteAsync(batch, sync.Config, cancellationToken, origin);
        }
    }
}
