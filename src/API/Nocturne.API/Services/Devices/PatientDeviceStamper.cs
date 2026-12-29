using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// Default <see cref="IPatientDeviceStamper"/>: matches records against the patient devices whose
/// usage window covers the record's timestamp, strongest signal first.
/// </summary>
/// <remarks>
/// Matching ladder per record: (1) unique serial-number match of a candidate's
/// <see cref="PatientDevice.SerialNumber"/> inside the record's device string; (2) the single
/// candidate whose manufacturer is compatible with the record's data source. A source that maps to
/// a specific manufacturer (e.g. "dexcom-connector") excludes candidates of other manufacturers;
/// aggregator and uploader sources (Glooko, Nightscout, xDrip) constrain nothing. Records that
/// remain ambiguous — e.g. two same-manufacturer CGMs on one connector with no serial in the data —
/// are left unstamped rather than guessed.
/// </remarks>
/// <seealso cref="DeviceService"/>
internal sealed class PatientDeviceStamper : IPatientDeviceStamper
{
    private readonly IPatientDeviceRepository _patientDeviceRepository;
    private readonly DeviceDateClockResolver _deviceDates;
    private readonly ILogger<PatientDeviceStamper> _logger;

    public PatientDeviceStamper(
        IPatientDeviceRepository patientDeviceRepository,
        DeviceDateClockResolver deviceDates,
        ILogger<PatientDeviceStamper> logger)
    {
        _patientDeviceRepository = patientDeviceRepository ?? throw new ArgumentNullException(nameof(patientDeviceRepository));
        _deviceDates = deviceDates ?? throw new ArgumentNullException(nameof(deviceDates));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public Task StampAsync(
        IReadOnlyList<IDeviceAttributed> records,
        IReadOnlyList<DeviceCategory> categories,
        string? batchSource,
        CancellationToken ct = default) =>
        TryStampAsync(records, categories, batchSource, ct);

    /// <inheritdoc />
    public async Task<bool> TryStampAsync(
        IReadOnlyList<IDeviceAttributed> records,
        IReadOnlyList<DeviceCategory> categories,
        string? batchSource,
        CancellationToken ct = default)
    {
        try
        {
            await StampCoreAsync(records, categories, batchSource, ct);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve PatientDeviceId for batch from {Source}", batchSource);
            return false;
        }
    }

    private async Task StampCoreAsync(
        IReadOnlyList<IDeviceAttributed> records,
        IReadOnlyList<DeviceCategory> categories,
        string? batchSource,
        CancellationToken ct)
    {
        var unstamped = records.Where(r => !r.PatientDeviceId.HasValue).ToList();
        if (unstamped.Count == 0) return;

        var min = unstamped.Min(r => r.Timestamp);
        var max = unstamped.Max(r => r.Timestamp);
        var candidates = (await _patientDeviceRepository.GetByDateRangeAsync(min, max, ct))
            .Where(d => categories.Contains(d.DeviceCategory))
            .ToList();
        if (candidates.Count == 0) return;

        DeviceDateClock? clock = null;
        if (unstamped.Any(r => PatientDeviceUsage.PossibleOffset(r.UtcOffset) is null))
            clock = await _deviceDates.ResolveAsync(ct);

        var unresolved = 0;
        foreach (var record in unstamped)
        {
            var date = PatientDeviceUsage.LocalDate(record.Timestamp, record.UtcOffset, clock);
            var active = candidates.Where(d => PatientDeviceUsage.Covers(d, date)).ToList();
            if (active.Count == 0) continue;

            var match = MatchBySerial(record, active) ?? MatchBySource(record, active, batchSource);
            if (match is not null)
                record.PatientDeviceId = match.Id;
            else
                unresolved++;
        }

        if (unresolved > 0)
            _logger.LogDebug(
                "Left {Count} record(s) from {Source} unattributed: multiple {Categories} devices match and no serial disambiguates",
                unresolved, batchSource, string.Join("/", categories));
    }

    /// <summary>
    /// Serials shorter than this are too likely to occur incidentally inside device strings
    /// ("G6" in "xDrip-DexcomG6") to be trusted as a substring match.
    /// </summary>
    private const int MinSerialMatchLength = 5;

    /// <summary>
    /// Matches a candidate whose serial number appears in the record's device string. When several
    /// serials match (one a prefix of another), the longest wins; two distinct devices tying on the
    /// same matched serial is ambiguous and matches nothing.
    /// </summary>
    private static PatientDevice? MatchBySerial(IDeviceAttributed record, List<PatientDevice> active)
    {
        if (string.IsNullOrEmpty(record.Device)) return null;

        var matches = active
            .Where(d => d.SerialNumber is { Length: >= MinSerialMatchLength }
                && record.Device.Contains(d.SerialNumber, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.SerialNumber!.Length)
            .ToList();

        if (matches.Count == 0) return null;
        if (matches.Count == 1) return matches[0];

        return matches[0].SerialNumber!.Length > matches[1].SerialNumber!.Length ? matches[0] : null;
    }

    /// <summary>
    /// Matches the single candidate compatible with the record's data source. Compatibility only
    /// constrains manufacturer-specific connector sources; any other source (aggregator, uploader
    /// app, null) is compatible with every candidate, so a lone active device still matches.
    /// </summary>
    private static PatientDevice? MatchBySource(IDeviceAttributed record, List<PatientDevice> active, string? batchSource)
    {
        var source = record.DataSource ?? batchSource;
        var compatible = active.Where(d => IsCompatible(d, source)).ToList();
        return compatible.Count == 1 ? compatible[0] : null;
    }

    private static bool IsCompatible(PatientDevice device, string? source)
    {
        var required = ConnectorMetadataService.ManufacturerOfDataSource(source);
        return required is null
            || string.Equals(ManufacturerOf(device), required, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Catalog manufacturer when the device is catalog-linked, else its own Manufacturer field.</summary>
    private static string? ManufacturerOf(PatientDevice device)
        => device.CatalogId is not null
            ? DeviceCatalog.GetById(device.CatalogId)?.Manufacturer ?? device.Manufacturer
            : device.Manufacturer;
}
