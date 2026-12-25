using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.GlookoXt.Services;

/// <summary>
///     Imports a Glooko XT account over one Socket.IO session per run. One record can hold a reading, a dose and carbs,
///     so all types share each window. The account is read a <see cref="GlookoXtConstants.Step"/> at a time, newest
///     first, and each step is stored before the next is read, so a long history needs more than one run and a failure
///     loses one step.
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
    private readonly GlookoXtRecordMapper _recordMapper = new(logger, timeProvider);
    private readonly GlookoXtExportMapper _exportMapper = new(logger, timeProvider);

    public override string ServiceName => "Glooko XT";

    /// <summary>The types that only the CSV export carries.</summary>
    private static readonly SyncDataType[] ExportTypes =
        [SyncDataType.StateSpans, SyncDataType.Profiles, SyncDataType.DeviceEvents];

    /// <summary>The vendor state is only the <see cref="GlookoXtReadPosition"/>.</summary>
    protected override bool ResetClearsVendorState => true;

    protected override bool NeedsSignIn(SyncRequest request, GlookoXtConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Count > 0;

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request, GlookoXtConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        var types = ResolveActiveTypes(request, config);
        var result = new SyncResult { Success = true };
        if (types.Count == 0 || session.Token is not { } token)
            return result;

        result.SignInExpiresAt = GlookoXtJwt.TryGetExpiry(token);
        try
        {
            await using var reader = await GlookoXtReader.OpenAsync(dataClient, token, _logger, Clock, cancellationToken);
            TrackSuccessfulRequest();
            var run = new Run(reader, result, types, config, cancellationToken);
            if (request.Resume.Scheduled)
                await ReadOnAsync(run);
            else
                await ReadRangeAsync(run, request);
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
    }

    /// <summary>What every step of one run works with.</summary>
    private sealed record Run(
        GlookoXtReader Reader, SyncResult Result, HashSet<SyncDataType> Types, GlookoXtConnectorConfiguration Config,
        CancellationToken Cancellation)
    {
        /// <summary>Where the last step started and its first basal change, for the step below that meets it.</summary>
        public (DateTime From, DateTime? FirstBasalAt)? Above { get; set; }

        /// <summary>Whether the export failed, so that the run asks for no other.</summary>
        public bool ExportFailed { get; set; }
    }

    private DateTime End(DateTime now) => now + GlookoXtConstants.FutureSlack;

    private async Task ReadRangeAsync(Run run, SyncRequest request)
    {
        var from = AsUtc(request.From ?? ConcreteFirstSyncStart(run.Config));
        var to = AsUtc(request.To ?? End(Clock.GetUtcNow().UtcDateTime));
        if (from >= to)
            return;

        foreach (var (start, end) in DateChunker.ChunkNewestFirst(from, to, GlookoXtConstants.Step))
            await StoreStepAsync(run, start, end);
    }

    private static DateTime AsUtc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);

    /// <summary>
    ///     A scheduled run: what is new since the last one, once a day the last
    ///     <see cref="GlookoXtConstants.LateRecords"/>, then the history still owed until the run has used its time
    ///     for it. The position is stored after each step that was stored whole.
    /// </summary>
    private async Task ReadOnAsync(Run run)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var start = ConcreteFirstSyncStart(run.Config);
        var account = HashUtils.StableGuid(run.Config.Email.Trim().ToLowerInvariant());
        string[] types = [.. run.Types.Select(type => type.ToString()).Order(StringComparer.Ordinal)];

        // Another account, or a type that was not read before, has all its history to read.
        var position = await VendorStateAsync<GlookoXtReadPosition>(GlookoXtReadPosition.StateKey, run.Cancellation);
        if (position?.Account != account || types.Except(position.Types).Any())
            position = null;

        var late = position is null || now - position.LateReadAt >= TimeSpan.FromDays(1);
        var from = position?.ReadUpTo - GlookoXtConstants.ReadOverlap ?? start;
        if (late)
            from = TimeBounds.Earlier(from, now - GlookoXtConstants.LateRecords);

        var next = new GlookoXtReadPosition(
            now, late ? now : position!.LateReadAt, account, types, position?.OwedFrom, position?.OwedTo).Owing(from, End(now));
        while (next is { OwedFrom: { } owedFrom, OwedTo: { } owedTo })
        {
            var step = TimeBounds.Later(AsUtc(owedFrom), AsUtc(owedTo) - GlookoXtConstants.Step);

            // The new part alone, so that what lies between it and the older part is not read again.
            if (from < owedTo && from > step)
                step = from;
            if (!await StoreStepAsync(run, step, AsUtc(owedTo)))
                return;

            var below = step == from && position is { OwedTo: { } olderTo } ? TimeBounds.Earlier(step, AsUtc(olderTo)) : step;
            next = below > owedFrom ? next with { OwedTo = below } : next with { OwedFrom = null, OwedTo = null };
            await SetVendorStateAsync(GlookoXtReadPosition.StateKey, next, run.Cancellation);

            // A stop inside the last days would join them with the older part.
            if (BackfillBudgetSpent && (below <= from || from < now - GlookoXtConstants.LateRecords))
                return;
        }
    }

    /// <returns>Whether everything of the step was read and stored.</returns>
    private async Task<bool> StoreStepAsync(Run run, DateTime from, DateTime to)
    {
        var (reader, result, types, config, cancellationToken) = run;
        cancellationToken.ThrowIfCancellationRequested();
        await ReportSyncMessageAsync(
            SyncMessageType.FetchingData,
            new()
            {
                ["from"] = from.ToString("MMM dd", CultureInfo.InvariantCulture),
                ["to"] = to.ToString("MMM dd", CultureInfo.InvariantCulture),
            },
            cancellationToken);

        var records = await reader.RecordsAsync(from, to, cancellationToken);
        var unit = GlookoXtGlucoseUnits.Resolve(reader.Account?.Unit, records);
        if (unit is null && records.Any(record => record.Glycemia > 0 || record.GlycemiaCgm > 0))
            RecordNamedFailure(
                result, ConnectorSyncReason.AnswerUnreadable,
                "The Glooko XT account and its values do not agree on one glucose unit; no glucose was stored");

        var batch = _recordMapper.Map(records, unit, reader.ProductNames, run.Above?.From == to ? run.Above?.FirstBasalAt : null);
        run.Above = (from, batch.TempBasals.Count > 0 ? batch.TempBasals.Min(basal => basal.StartTimestamp) : null);
        await MapExportAsync(run, from, to, unit, batch);

        await PublishRecordTypeAsync(result, types, batch.SensorGlucose, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.BGChecks, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.Boluses, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.BolusCalculations, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.BasalInjections, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.CarbIntakes, config, cancellationToken);
        await PublishTempBasalsAsync(batch, run);
        await PublishRecordTypeAsync(result, types, batch.DeviceEvents, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.SystemEvents, config, cancellationToken, "alarms");
        await PublishRecordTypeAsync(result, types, batch.StateSpans, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.Profiles, config, cancellationToken);
        await PublishRecordTypeAsync(result, types, batch.Notes, config, cancellationToken);
        return result.Success;
    }

    /// <summary>
    ///     Adds what the export holds to <paramref name="batch"/>. An export that fails must hold back no reading and no
    ///     dose, so it fails the run and the step is stored without it.
    /// </summary>
    private async Task MapExportAsync(Run run, DateTime from, DateTime to, GlucoseUnit? unit, GlookoXtMappedBatch batch)
    {
        if (run.ExportFailed || !ExportTypes.Any(run.Types.Contains))
            return;

        try
        {
            _exportMapper.Map([await run.Reader.ExportAsync(from, to, run.Cancellation)], from, to, unit, batch);
            if (batch.CoveredModes.Count > 0 && Publisher is { } publisher && run.Types.Contains(SyncDataType.StateSpans))
            {
                var stored = (await publisher.Metadata.GetStateSpansKeyedAsync(
                        [.. batch.CoveredModes.Select(mode => mode.OriginalId!)], run.Cancellation))
                    .Select(span => span.OriginalId).ToHashSet();
                batch.StateSpans.AddRange(batch.CoveredModes.Where(mode => stored.Contains(mode.OriginalId)));
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, run.Cancellation) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            run.ExportFailed = true;
            RecordSyncError(run.Result, ex);
        }
    }

    /// <summary>
    ///     A publish skips a rate that is stored, so the one that was newest at the last run would never get its end.
    ///     Those with an end are moved onto their stored rows first. A record that could not be read can be a rate that
    ///     is stored, so then the publish deletes none.
    /// </summary>
    private Task PublishTempBasalsAsync(GlookoXtMappedBatch batch, Run run) =>
        PublishRecordTypeAsync(
            run.Result, run.Types, batch.TempBasals, run.Config, run.Cancellation,
            publish: Recorrecting
                ? null
                : async (target, spans, source, origin, token) =>
                {
                    var ended = await target.Treatments.RedateTempBasalsAsync(
                        spans.Where(span => span.EndTimestamp is not null), source, token);
                    return await target.Treatments.PublishTempBasalsAsync(
                        spans, source, origin, token, reconcile: batch.Unreadable == 0) && ended;
                });
}
