using Microsoft.EntityFrameworkCore;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Services.Uploads;
using Nocturne.API.Services.V4;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// Publishes CGM glucose readings from connectors into the Nocturne domain, writing to both the
/// legacy <see cref="IEntryService"/> and the v4 <see cref="ISensorGlucoseRepository"/>.
/// </summary>
/// <seealso cref="IGlucosePublisher"/>
internal sealed class GlucosePublisher : ConnectorPublisherBase, IGlucosePublisher
{
    private readonly IEntryService _entryService;
    private readonly ISensorGlucoseRepository _sensorGlucoseRepository;
    private readonly IMeterGlucoseRepository _meterGlucoseRepository;
    private readonly ICalibrationRepository _calibrationRepository;
    private readonly IPatientDeviceStamper _patientDeviceStamper;
    private readonly IDecomposedEntryKeys _entryKeys;
    private readonly WithdrawnReadings _withdrawn;
    private readonly TimeProvider _time;

    public GlucosePublisher(
        IEntryService entryService,
        IDecomposedEntryKeys entryKeys,
        WithdrawnReadings withdrawn,
        ISensorGlucoseRepository sensorGlucoseRepository,
        IMeterGlucoseRepository meterGlucoseRepository,
        ICalibrationRepository calibrationRepository,
        IPatientDeviceStamper patientDeviceStamper,
        IAuditContext auditContext,
        PublishSkipTally skips,
        ITenantAccessor tenantAccessor,
        IDocumentProcessingService processing,
        TimeProvider time,
        IRejectedUploadRecorder rejected,
        ILogger<GlucosePublisher> logger)
        : base(auditContext, skips, tenantAccessor, processing, logger, rejected ?? throw new ArgumentNullException(nameof(rejected)))
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _entryService = entryService ?? throw new ArgumentNullException(nameof(entryService));
        _sensorGlucoseRepository = sensorGlucoseRepository ?? throw new ArgumentNullException(nameof(sensorGlucoseRepository));
        _meterGlucoseRepository = meterGlucoseRepository ?? throw new ArgumentNullException(nameof(meterGlucoseRepository));
        _calibrationRepository = calibrationRepository ?? throw new ArgumentNullException(nameof(calibrationRepository));
        _patientDeviceStamper = patientDeviceStamper ?? throw new ArgumentNullException(nameof(patientDeviceStamper));
        _withdrawn = withdrawn ?? throw new ArgumentNullException(nameof(withdrawn));
        _entryKeys = entryKeys ?? throw new ArgumentNullException(nameof(entryKeys));
    }

    /// <remarks>
    /// Empty batches skip the write for the reason <see cref="ConnectorPublisherBase.PublishAsync"/>
    /// does: a connector sync that found nothing new still calls its publishers, and a write of no
    /// records has nothing for the entry service to decide against. Every reading written carries the
    /// fingerprint of the entry it came from (<see cref="UpstreamFingerprintScope"/>), which
    /// <see cref="PublishRecentEntriesAsync"/> compares against.
    /// </remarks>
    public async Task<bool> PublishEntriesAsync(
        IEnumerable<Entry> entries,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        try
        {
            var entryList = entries.ToList();
            if (entryList.Count == 0) return true;

            using var scope = UpstreamFingerprintScope.Open(
                FingerprintsOf(entryList, source, e => e.DataSource, UpstreamFingerprint));
            var written = await _entryService.CreateEntriesAsync(entryList, origin, cancellationToken);
            RecordSkippedDeleted(written.SkippedDeleted);
            RecordRefused(written.Rejected.Count);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to publish entries for {Source}", source);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<int?> PublishRecentEntriesAsync(
        IEnumerable<Entry> entries,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        List<Entry> selected;
        try
        {
            using (PushSystemAudit())
                selected = await SelectForRepublishAsync([.. entries.Where(e => e.Id is { Length: > 0 })], source, cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to compare recent entries with what is stored for {Source}", source);
            return null;
        }

        if (selected.Count == 0)
            return 0;

        return await PublishEntriesAsync(selected, source, origin, cancellationToken) ? selected.Count : null;
    }

    /// <summary>
    /// The entries of <paramref name="entries"/> to write, by <see cref="ConnectorPublisherBase.SelectByFingerprintAsync{TRecord}"/>.
    /// One nothing holds is written, unless it is <c>isValid: false</c>, or a write-back copy returning
    /// under the <see cref="ProcessableDocumentBase.UpstreamIdentifier"/> of a held record or under the
    /// 24-hex prefix a held uuid legacy id is written back as
    /// (<see cref="ILegacyKeyedRepository{TRecord}.ResolveUuidLegacyIdsAsync"/>). One <paramref name="source"/>
    /// holds is written when it is <c>isValid: false</c>, whatever its fingerprint.
    /// </summary>
    private async Task<List<Entry>> SelectForRepublishAsync(
        List<Entry> entries, string source, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
            return [];

        string[] ids = [.. entries.Select(e => e.Id!)];
        List<WireLegacyId> uuids =
        [
            .. await _sensorGlucoseRepository.ResolveUuidLegacyIdsAsync(ids, cancellationToken),
            .. await _meterGlucoseRepository.ResolveUuidLegacyIdsAsync(ids, cancellationToken),
            .. await _calibrationRepository.ResolveUuidLegacyIdsAsync(ids, cancellationToken),
        ];
        var writtenBackAs = uuids.ToLookup(u => u.WireId, u => u.LegacyId, StringComparer.Ordinal);

        return await SelectByFingerprintAsync(
            _entryKeys, source, entries, await _entryService.ReadPulledCopiesAsync(entries, cancellationToken),
            uuids.Select(u => u.LegacyId), UpstreamFingerprint,
            (entry, held) =>
            {
                var echo = writtenBackAs[entry.Id!].Any(held.Contains)
                           || (entry.UpstreamIdentifier is { Length: > 0 } identifier && held.Contains(identifier));
                return !echo && entry.IsValid != false;
            },
            entry => entry.IsValid == false,
            cancellationToken);
    }

    /// <summary>
    /// The <see cref="DecomposerBase.Fingerprint"/> of an upstream entry, <c>isValid</c> included. The raw
    /// quality and sensor status, and the side of the sensor's range, are hashed only when present, so an
    /// unflagged entry keeps its stored hash.
    /// </summary>
    internal static string UpstreamFingerprint(Entry e)
    {
        object?[] fields =
        [
            e.Type, e.Mills, e.Sgv, e.Mgdl, e.Mbg, e.Direction, e.Trend, e.TrendRate, e.Delta, e.Noise,
            e.Filtered, e.Unfiltered, e.Rssi, e.Slope, e.Intercept, e.Scale, e.Device, e.Notes, e.IsValid,
        ];
        if (e.Quality is not null || e.SensorStatus is not null)
            fields = [.. fields, "quality", e.Quality, e.SensorStatus];
        if (e.OutsideSensorRange is not null)
            fields = [.. fields, "outsideSensorRange", e.OutsideSensorRange];

        return DecomposerBase.Fingerprint(fields);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredEntryIdsAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _entryKeys.GetStoredFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<DateTime>> GetHeldSensorGlucoseTimesAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _sensorGlucoseRepository.GetHeldTimesAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public async Task<int> DeleteEntriesAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default)
    {
        using (PushSystemAudit())
        {
            return await InPartsAsync(legacyIds, ids => _withdrawn.DeletingAsync(source, ids, async () =>
                await _sensorGlucoseRepository.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, cancellationToken)
                + await _meterGlucoseRepository.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, cancellationToken)
                + await _calibrationRepository.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, cancellationToken)));
        }
    }

    /// <inheritdoc />
    public Task<HeldLegacyIds> GetHeldSensorGlucoseIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        => _sensorGlucoseRepository.GetHeldLegacyIdsAsync(legacyIds, cancellationToken);

    /// <inheritdoc />
    public async Task<int> DeleteSensorGlucoseAsync(
        string source, IReadOnlySet<string> legacyIds, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        using (PushSystemAudit())
            return await _sensorGlucoseRepository.DeleteFromSourceAsync(source, legacyIds, origin, cancellationToken);
    }

    /// <remarks>
    /// A reading <see cref="FutureDatedReadings"/> refuses is not written, is counted as refused and its cause is kept
    /// in the rejected uploads; the rest of the batch is written.
    /// </remarks>
    public async Task<bool> PublishSensorGlucoseAsync(
        IEnumerable<SensorGlucose> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => await PublishAsync(
            await WithoutFutureDatedAsync(records.ToList(), source), _sensorGlucoseRepository, source, origin, cancellationToken,
            beforeWrite: recordList => _patientDeviceStamper.StampAsync(
                recordList, DeviceAttributionCategories.SensorGlucose, source, cancellationToken));

    private async Task<List<SensorGlucose>> WithoutFutureDatedAsync(List<SensorGlucose> records, string source)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var kept = await WithoutRefusedAsync(
            records, r => FutureDatedReadings.IsRefused(r.Timestamp, now) ? FutureDatedReadings.Message : null,
            r => UnstorableText.Of(r, source));
        if (kept.Count == records.Count)
            return records;

        Logger.LogWarning(
            "Refused {Refused} of {Submitted} sensor glucose readings from {Source} dated more than {Margin} after the server time, the latest at {Latest:o}",
            records.Count - kept.Count, records.Count, source, FutureDatedReadings.Margin, records.Max(r => r.Timestamp));
        return kept;
    }

    /// <inheritdoc cref="ConnectorPublisherBase.LatestTimestampAsync" />
    /// <remarks>
    /// The v1 <c>entries</c> collection spans CGM readings (sensor glucose) and manual BG checks
    /// (meter glucose).
    /// </remarks>
    public Task<DateTime?> GetLatestEntryTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => LatestTimestampAsync(
            () => _sensorGlucoseRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _meterGlucoseRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken));

    public Task<DateTime?> GetLatestSensorGlucoseTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => _sensorGlucoseRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken);

}
