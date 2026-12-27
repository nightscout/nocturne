using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Default <see cref="ICanonicalGlucoseService"/>: canonical reads of the glucose store, demo data
/// only where <see cref="DemoReadScope"/> shows it and none elsewhere.
/// </summary>
internal sealed class CanonicalGlucoseService : ICanonicalGlucoseService
{
    /// <summary>
    /// Row cap for <see cref="GetRecentAsync"/>, newest first. Most callers ask for minutes. The alert
    /// engine's read of a batch that fills a gap can ask for 24 hours: past 500 readings (over 8 hours of
    /// a 1-minute source) the gap reads as unfilled, which errs toward sending an answered alert again.
    /// </summary>
    private const int RecentFetchLimit = 500;

    private const int WindowPageSize = 1000;

    /// <summary>How old the primary CGM's newest reading with a value may be while it counts as sending.</summary>
    internal static readonly TimeSpan PrimarySendsWithin = TimeSpan.FromMinutes(GlucoseConstants.StaleAfterMinutes);

    private readonly ISensorGlucoseRepository _sensorGlucoseRepository;
    private readonly DemoReadScope _demoData;
    private readonly IPrimaryCgm _primaryCgm;
    private readonly TimeProvider _time;

    public CanonicalGlucoseService(
        ISensorGlucoseRepository sensorGlucoseRepository,
        DemoReadScope demoData,
        IPrimaryCgm primaryCgm,
        TimeProvider time)
    {
        _primaryCgm = primaryCgm ?? throw new ArgumentNullException(nameof(primaryCgm));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _sensorGlucoseRepository = sensorGlucoseRepository ?? throw new ArgumentNullException(nameof(sensorGlucoseRepository));
        _demoData = demoData ?? throw new ArgumentNullException(nameof(demoData));
    }

    /// <inheritdoc />
    public async Task<SensorGlucose?> GetLatestAsync(CancellationToken ct = default)
    {
        // No lower bound: delayed-sync sources (hours-late connector chunks) must still surface
        // a latest value. No upper bound either: the newest stored reading is what a caller
        // compares with its own bound (AlertReadings.SelectAsync).
        var latest = await ReadAsync(from: null, to: null, limit: 1, after: null, descending: true, ct);
        return latest.Count > 0 ? latest[0] : null;
    }

    /// <inheritdoc />
    public async Task<SensorGlucose?> GetLatestTrustedAsync(CancellationToken ct = default)
    {
        var (source, streams) = Selection;
        var latest = await _sensorGlucoseRepository.GetTrustedAsync(
            from: null, to: DeviceClockSkew.LatestCredible(_time.GetUtcNow().UtcDateTime),
            limit: 1, offset: 0, descending: true, ct, source, streams);
        return latest.FirstOrDefault();
    }

    /// <inheritdoc />
    public Task<SensorGlucose?> GetPrimaryAsync(DateTime now, CancellationToken ct = default) =>
        GetPrimaryAsync(now, DeviceClockSkew.LatestCredible(now), ct);

    /// <inheritdoc />
    public async Task<SensorGlucose?> GetPrimaryAsync(DateTime now, DateTime notAfter, CancellationToken ct = default) =>
        await _primaryCgm.InUseAsync(ct) is { } primary
            ? await _sensorGlucoseRepository.GetLatestUsableOfDeviceAsync(
                primary, now - PrimarySendsWithin, notAfter, Selection.Source, ct)
            : null;

    /// <inheritdoc />
    public Task<IReadOnlyList<SensorGlucose>> GetUsableOfDeviceAsync(
        Guid patientDeviceId, DateTime since, DateTime to, CancellationToken ct = default) =>
        _sensorGlucoseRepository.GetUsableOfDeviceAsync(patientDeviceId, since, to, Selection.Source, ct);

    /// <inheritdoc />
    public async Task<SensorGlucose?> GetLatestAsync(DateTime notAfter, CancellationToken ct = default)
    {
        var latest = await ReadAsync(from: null, to: notAfter, limit: 1, after: null, descending: true, ct);
        return latest.Count > 0 ? latest[0] : null;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SensorGlucose>> GetRecentAsync(DateTime since, CancellationToken ct = default)
        => ReadAsync(
            since, to: DeviceClockSkew.LatestCredible(_time.GetUtcNow().UtcDateTime), RecentFetchLimit, after: null,
            descending: true, ct);

    /// <inheritdoc />
    public Task<SensorGlucose?> GetLatestUsableAsync(DateTime since, DateTime notAfter, CancellationToken ct = default)
    {
        var (source, streams) = Selection;
        return _sensorGlucoseRepository.GetLatestUsableAsync(since, notAfter, source, streams, ct);
    }

    /// <inheritdoc />
    public async Task<SensorGlucose?> GetEarliestAsync(
        DateTime since, DateTime notAfter, SensorGlucose? after = null, CancellationToken ct = default)
    {
        var earliest = await ReadAsync(since, notAfter, limit: 1, after, descending: false, ct);
        return earliest.Count > 0 ? earliest[0] : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorGlucose>> GetWindowAsync(
        DateTime since, DateTime to, CancellationToken ct = default)
    {
        var window = new List<SensorGlucose>();
        while (true)
        {
            var page = await ReadAsync(since, to, WindowPageSize, window.Count == 0 ? null : window[^1],
                descending: true, ct);
            window.AddRange(page);
            if (page.Count < WindowPageSize)
                return window;
        }
    }

    /// <inheritdoc />
    public Task<SensorGlucose?> GetStreamPredecessorAsync(
        SensorGlucose reading, DateTime since, CancellationToken ct = default)
        => _sensorGlucoseRepository.GetStreamPredecessorAsync(reading, since, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<(SensorGlucose Reading, Guid? DuplicateOf)>> GetStreamSeriesAsync(
        SensorGlucose newest, DateTime since, CancellationToken ct = default)
        => _sensorGlucoseRepository.GetStreamSeriesAsync(newest, since, ct);

    /// <summary>Demo data only where <see cref="DemoReadScope"/> shows it, and no ephemeral source elsewhere.</summary>
    private (string? Source, GlucoseStreams Streams) Selection => _demoData.ShowsDemoData
        ? (DataSources.DemoService, GlucoseStreams.Canonical)
        : (null, GlucoseStreams.CanonicalExcludingEphemeral);

    private async Task<IReadOnlyList<SensorGlucose>> ReadAsync(
        DateTime? from, DateTime? to, int limit, SensorGlucose? after, bool descending, CancellationToken ct)
    {
        var (source, streams) = Selection;
        return (await _sensorGlucoseRepository.GetAsync(
            from: from, to: to, device: null, source: source,
            limit: limit, offset: 0, descending: descending,
            afterTimestamp: after?.Timestamp, afterId: after?.Id, ct: ct, streams: streams)).ToList();
    }
}
