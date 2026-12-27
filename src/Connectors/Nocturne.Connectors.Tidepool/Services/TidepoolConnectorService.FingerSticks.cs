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
    /// <summary>How many finger sticks are looked up, written or deleted at a time.</summary>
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
                : ResumePointOf(request, sync.Config, SyncDataType.ManualBG, lastRead);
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
        if (await FingerStickHistoryReadAsync(cancellationToken) is null
            && await LookBackIsDueAsync(
                TidepoolConstants.FingerStickHistoryAttemptStamp, null, TidepoolConstants.LookBackInterval, now, cancellationToken))
        {
            await RecordLookBackAsync([TidepoolConstants.FingerStickHistoryAttemptStamp], now, cancellationToken);
            if (await ReadFingerSticksAsync(sync, null, null, cancellationToken, isHistory: true))
                await RecordLookBackAsync(
                    sync.ActiveTypes.Contains(SyncDataType.ManualBG)
                        ? [TidepoolConstants.FingerStickHistoryReadStamp, lookBackStamp]
                        : [TidepoolConstants.FingerStickHistoryReadStamp],
                    now, cancellationToken);
        }

        if (sync.ActiveTypes.Contains(SyncDataType.ManualBG)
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
            return await SaveFingerSticksAsync(sync, _fingerStickMapper.Map(answer), _ => null, cancellationToken);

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

        // A check that takes the place of a reading is announced as the delete of that reading is.
        var liveFrom = Clock.GetUtcNow().UtcDateTime - LiveSpan;
        WriteOrigin? OriginOf(FingerStick stick) =>
            stick.Check.Timestamp < liveFrom && (isHistory || IsReading(stick)) ? WriteOrigin.Backfill
                : IsReading(stick) ? WriteOrigin.Live
                : null;
        if (!await SaveFingerSticksAsync(
                sync, [.. chosen.Where(stick => !copies.ContainsKey(stick))], OriginOf, cancellationToken))
            return false;

        // Only now, so that a stick is never missing, and the copies first: a run that stops between leaves no copy
        // without the original that hides it from the next run.
        var hidden = chosen.Where(copies.ContainsKey).ToList();
        foreach (var batch in hidden.Chunk(FingerStickBatch))
            await publisher.Treatments.WithdrawTreatmentsAsync(
                SyncDataType.ManualBG, ConnectorSource, IdsOf(batch), cancellationToken);
        foreach (var part in chosen.Where(IsReading).GroupBy(stick => (IsOriginal: !copies.ContainsKey(stick), Origin: OriginOf(stick)!.Value))
                     .OrderBy(part => part.Key.IsOriginal))
            foreach (var batch in part.Chunk(FingerStickBatch))
                await publisher.Glucose.DeleteSensorGlucoseAsync(ConnectorSource, IdsOf(batch), part.Key.Origin, cancellationToken);

        return true;

        bool IsReading(FingerStick stick) => readings.Contains(stick.Check.LegacyId!);

        static HashSet<string> IdsOf(IEnumerable<FingerStick> sticks) =>
            sticks.Select(stick => stick.Check.LegacyId!).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    ///     Publishes the checks of <paramref name="sticks"/>, the newest first, each with the origin of
    ///     <paramref name="originOf"/> or, for null, that of the run.
    /// </summary>
    private async Task<bool> SaveFingerSticksAsync(
        TypeSync sync, List<FingerStick> sticks, Func<FingerStick, WriteOrigin?> originOf, CancellationToken cancellationToken)
    {
        var isOn = sync.ActiveTypes.Contains(SyncDataType.ManualBG);
        if (isOn && sticks.Count == 0)
            await PublishRecordTypeAsync(sync.Result, sync.ActiveTypes, new List<BGCheck>(), sync.Config, cancellationToken);

        foreach (var part in Enumerable.Reverse(sticks).GroupBy(originOf))
        {
            foreach (var batch in part.Select(stick => stick.Check).Chunk(FingerStickBatch))
            {
                if (!(isOn
                        ? await PublishRecordTypeAsync(sync.Result, sync.ActiveTypes, [.. batch], sync.Config, cancellationToken, origin: part.Key)
                        : await PublishByRouteAsync(batch, sync.Config, cancellationToken, part.Key)))
                    return false;
            }
        }

        return true;
    }
}
