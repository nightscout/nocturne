using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.GlookoXt.Services;

/// <summary>
///     Imports a Glooko XT account. One Socket.IO session per run reads the whole window, and one record can hold a
///     reading, a dose and carbs, so every type of the run shares the window.
/// </summary>
public class GlookoXtConnectorService(
    HttpClient httpClient,
    IConnectorServerResolver<GlookoXtConnectorConfiguration> serverResolver,
    ILogger<GlookoXtConnectorService> logger,
    IRetryDelayStrategy retryDelayStrategy,
    GlookoXtAuthTokenProvider tokenProvider,
    IGlookoXtDataClient dataClient,
    TimeProvider timeProvider,
    IConnectorPublisher? publisher = null)
    : TokenConnectorService<GlookoXtConnectorConfiguration, GlookoXtAuthTokenProvider>(
        httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
{
    private readonly GlookoXtReader _reader = new(dataClient, logger, timeProvider);
    private readonly GlookoXtRecordMapper _recordMapper = new(logger, timeProvider);
    private readonly GlookoXtExportMapper _exportMapper = new(logger, timeProvider);

    public override string ServiceName => "Glooko XT";

    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps =>
        new Dictionary<string, IReadOnlyCollection<SyncDataType>>
        {
            [GlookoXtConstants.ReadUpToStamp] = SupportedDataTypes,
            [GlookoXtConstants.LateRecordsReadStamp] = SupportedDataTypes,
        };

    protected override bool NeedsSignIn(SyncRequest request, GlookoXtConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Count > 0;

    /// <summary>
    ///     Starts a scheduled run <see cref="GlookoXtConstants.ResumeOverlap"/> below the last run that stored all it
    ///     read, and once a day <see cref="GlookoXtConstants.LateRecords"/> back.
    /// </summary>
    /// <remarks>
    ///     The connector keeps its own stamps: the newest stored record of a family says nothing about a person who has
    ///     none, for whom every run would read the whole history.
    /// </remarks>
    protected override async Task<SyncResult> RunScheduledAsync(
        SyncRequest request, ResumePoints resume, Func<ResumePoints, Task<SyncResult>> run,
        GlookoXtConnectorConfiguration config, CancellationToken cancellationToken)
    {
        if (ResolveActiveTypes(request, config).Count == 0)
            return await run(resume);

        var now = Clock.GetUtcNow().UtcDateTime;
        var readUpTo = await ResumeStampAsync(GlookoXtConstants.ReadUpToStamp, cancellationToken);
        var readLate = await ResumeStampAsync(GlookoXtConstants.LateRecordsReadStamp, cancellationToken);
        var late = readLate is null || now - readLate >= TimeSpan.FromDays(1);

        var start = readUpTo - GlookoXtConstants.ResumeOverlap ?? ConcreteFirstSyncStart(config);
        if (late)
            start = TimeBounds.Earlier(start, now - GlookoXtConstants.LateRecords);

        var result = await run(resume.StartingAt(start));
        if (result.Success)
            await SetResumeStampsAsync(
                late
                    ? new Dictionary<string, DateTime?>
                    {
                        [GlookoXtConstants.ReadUpToStamp] = now, [GlookoXtConstants.LateRecordsReadStamp] = now,
                    }
                    : new Dictionary<string, DateTime?> { [GlookoXtConstants.ReadUpToStamp] = now },
                cancellationToken);
        return result;
    }

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request, GlookoXtConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        var types = ResolveActiveTypes(request, config);
        var result = new SyncResult { Success = true };
        if (types.Count == 0 || session.Token is not { } token)
            return result;

        result.SignInExpiresAt = GlookoXtJwt.TryGetExpiry(token);
        var from = DateTime.SpecifyKind(ConcreteWindowStart(request, ResumeFamily.Treatments), DateTimeKind.Utc);
        var to = DateTime.SpecifyKind(request.To ?? Clock.GetUtcNow().UtcDateTime + GlookoXtConstants.FutureSlack, DateTimeKind.Utc);
        if (from >= to)
            return result;

        try
        {
            var read = await _reader.ReadAsync(token, from, to, types, ReportWindowAsync, cancellationToken);
            TrackSuccessfulRequest();
            await StoreAsync(read, from, result, types, config, cancellationToken);
        }
        catch (GlookoXtSessionException ex)
        {
            TokenProvider.InvalidateToken();
            TrackFailedAuthentication(ex.Reason);
            RecordNamedFailure(result, ex.Reason, ex.Message);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            RecordSyncError(result, ex);
        }

        return result;

        Task ReportWindowAsync(DateTime start, DateTime end) =>
            ReportSyncMessageAsync(
                SyncMessageType.FetchingData,
                new()
                {
                    ["from"] = start.ToString("MMM dd", CultureInfo.InvariantCulture),
                    ["to"] = end.ToString("MMM dd", CultureInfo.InvariantCulture),
                },
                cancellationToken);
    }

    private async Task StoreAsync(
        GlookoXtRead read, DateTime from, SyncResult result, HashSet<SyncDataType> types,
        GlookoXtConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var unit = GlookoXtGlucoseUnits.Resolve(read.Account?.Unit, read.Records);
        if (unit is null && read.Records.Any(record => record.Glycemia > 0))
        {
            RecordNamedFailure(
                result, ConnectorSyncReason.AnswerUnreadable,
                "Neither the Glooko XT account nor its values say which glucose unit they are in; nothing was stored");
            return;
        }

        var batch = _recordMapper.Map(read.Records, unit ?? GlucoseUnit.MgDl, read.ProductNames);
        _exportMapper.Map(read.Exports, from, unit, batch);
        if (batch.Skipped > 0)
            _logger.LogDebug("[{ConnectorSource}] {Skipped} Glooko XT records carried nothing to import", ConnectorSource, batch.Skipped);

        await PublishRecordTypeAsync(result, types, batch.SensorGlucose, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.BGChecks, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.Boluses, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.BolusCalculations, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.BasalInjections, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.CarbIntakes, config, cancellationToken);
        await PublishTempBasalsAsync(batch, result, types, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.DeviceEvents, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.SystemEvents, config, cancellationToken, "alarms");
        await PublishRecordTypeAsync(result, types, batch.StateSpans, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.Profiles, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.Notes, config, cancellationToken);
    }

    /// <summary>
    ///     A publish skips a rate that is stored, so the one that was newest at the last run would never get its end.
    ///     Those with an end are moved onto their stored rows first.
    /// </summary>
    private Task PublishTempBasalsAsync(
        GlookoXtMappedBatch batch, SyncResult result, HashSet<SyncDataType> types,
        GlookoXtConnectorConfiguration config, CancellationToken cancellationToken) =>
        PublishRecordTypeAsync(
            result, types, batch.TempBasals, config, cancellationToken,
            publish: Recorrecting
                ? null
                : async (target, spans, source, origin, token) =>
                {
                    var ended = await target.Treatments.RedateTempBasalsAsync(
                        spans.Where(span => span.EndTimestamp is not null), source, token);
                    return await target.Treatments.PublishTempBasalsAsync(spans, source, origin, token) && ended;
                });
}
