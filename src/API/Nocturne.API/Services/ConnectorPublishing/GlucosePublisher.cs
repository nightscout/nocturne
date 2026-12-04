using Microsoft.EntityFrameworkCore;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Infrastructure.Data.Services;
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

    public GlucosePublisher(
        IEntryService entryService,
        IDecomposedEntryKeys entryKeys,
        ISensorGlucoseRepository sensorGlucoseRepository,
        IMeterGlucoseRepository meterGlucoseRepository,
        ICalibrationRepository calibrationRepository,
        IPatientDeviceStamper patientDeviceStamper,
        IAuditContext auditContext,
        PublishSkipTally skips,
        ITenantAccessor tenantAccessor,
        ILogger<GlucosePublisher> logger)
        : base(auditContext, skips, tenantAccessor, logger)
    {
        _entryService = entryService ?? throw new ArgumentNullException(nameof(entryService));
        _sensorGlucoseRepository = sensorGlucoseRepository ?? throw new ArgumentNullException(nameof(sensorGlucoseRepository));
        _meterGlucoseRepository = meterGlucoseRepository ?? throw new ArgumentNullException(nameof(meterGlucoseRepository));
        _calibrationRepository = calibrationRepository ?? throw new ArgumentNullException(nameof(calibrationRepository));
        _patientDeviceStamper = patientDeviceStamper ?? throw new ArgumentNullException(nameof(patientDeviceStamper));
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
    /// The entries of <paramref name="entries"/> to write. One nothing holds is written, unless it is
    /// <c>isValid: false</c>, or a write-back copy returning under the
    /// <see cref="ProcessableDocumentBase.UpstreamIdentifier"/> of a held record or under the 24-hex
    /// prefix a held uuid legacy id is written back as
    /// (<see cref="ILegacyKeyedRepository{TRecord}.ResolveUuidLegacyIdsAsync"/>). One
    /// <paramref name="source"/> holds is written when it is <c>isValid: false</c>, or when its
    /// fingerprint differs from the one its rows carry, so an edit made in Nocturne survives until the
    /// source changes the entry. Rows that carry none take the entry as it stands: they are stamped
    /// here, not written. An entry only another source holds, or one the user deleted, is not written.
    /// </summary>
    private async Task<List<Entry>> SelectForRepublishAsync(
        List<Entry> entries, string source, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
            return [];

        var keys = entries.SelectMany(e => new[] { e.Id!, e.UpstreamIdentifier })
            .OfType<string>().Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
        string[] ids = [.. entries.Select(e => e.Id!)];
        List<WireLegacyId> uuids =
        [
            .. await _sensorGlucoseRepository.ResolveUuidLegacyIdsAsync(ids, cancellationToken),
            .. await _meterGlucoseRepository.ResolveUuidLegacyIdsAsync(ids, cancellationToken),
            .. await _calibrationRepository.ResolveUuidLegacyIdsAsync(ids, cancellationToken),
        ];
        keys.UnionWith(uuids.Select(u => u.LegacyId));
        var (held, deletedByUser) = await _entryKeys.GetHeldLegacyIdsAsync(keys, cancellationToken);
        var writtenBack = uuids.Where(u => held.Contains(u.LegacyId)).Select(u => u.WireId).ToHashSet(StringComparer.Ordinal);
        var stamped = await _entryKeys.GetFingerprintsFromSourceAsync(
            source, [.. entries.Select(e => e.Id!).Where(held.Contains)], cancellationToken);

        var selected = new List<Entry>();
        var baselines = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var id = entry.Id!;
            if (!held.Contains(id))
            {
                var echo = writtenBack.Contains(id)
                           || (entry.UpstreamIdentifier is { Length: > 0 } identifier && held.Contains(identifier));
                if (!echo && entry.IsValid != false)
                    selected.Add(entry);
                continue;
            }

            if (deletedByUser.Contains(id) || !stamped.TryGetValue(id, out var prior))
                continue;

            var fingerprint = UpstreamFingerprint(entry);
            if (entry.IsValid == false)
                selected.Add(entry);
            else if (prior.All(f => f is null))
                baselines[id] = fingerprint;
            else if (!prior.All(f => f == fingerprint))
                selected.Add(entry);
        }

        await _entryKeys.StampUnfingerprintedAsync(source, baselines, cancellationToken);
        return selected;
    }

    /// <summary>The <see cref="DecomposerBase.Fingerprint"/> of an upstream entry, <c>isValid</c> included.</summary>
    private static string UpstreamFingerprint(Entry e) => DecomposerBase.Fingerprint(
    [
        e.Type, e.Mills, e.Sgv, e.Mgdl, e.Mbg, e.Direction, e.Trend, e.TrendRate, e.Delta, e.Noise,
        e.Filtered, e.Unfiltered, e.Rssi, e.Slope, e.Intercept, e.Scale, e.Device, e.Notes, e.IsValid,
    ]);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredEntryIdsAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _entryKeys.GetStoredFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public async Task<int> DeleteEntriesAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default)
    {
        using (PushSystemAudit())
        {
            return await _sensorGlucoseRepository.DeleteFromSourceAsync(source, legacyIds, WriteOrigin.Live, cancellationToken)
                + await _meterGlucoseRepository.DeleteFromSourceAsync(source, legacyIds, WriteOrigin.Live, cancellationToken)
                + await _calibrationRepository.DeleteFromSourceAsync(source, legacyIds, WriteOrigin.Live, cancellationToken);
        }
    }

    public Task<bool> PublishSensorGlucoseAsync(
        IEnumerable<SensorGlucose> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishAsync(
            records, _sensorGlucoseRepository, source, origin, cancellationToken,
            beforeWrite: recordList => _patientDeviceStamper.StampAsync(
                recordList, DeviceAttributionCategories.SensorGlucose, source, cancellationToken));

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
