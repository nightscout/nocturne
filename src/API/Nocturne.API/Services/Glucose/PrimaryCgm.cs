using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// The CGM a person named the primary, as long as it is in use: alerts, the forecast Nocturne computes and the
/// current glucose on its own screens stay on it while it sends (<see cref="ICanonicalGlucoseService.GetPrimaryAsync(DateTime, CancellationToken)"/>). It is ranked before
/// every other CGM, so charts and statistics read it too wherever it sent.
/// </summary>
public interface IPrimaryCgm
{
    /// <summary>
    /// The named device, or null when none is named, or the named one is not in use today or was deleted. A share is
    /// told the id although it may not read the devices, so it is shown the current glucose the members are.
    /// </summary>
    Task<Guid?> InUseAsync(CancellationToken ct);

    /// <summary>What the named CGM is doing now, for a caller that may read the devices.</summary>
    Task<PrimaryCgmStatus> GetStatusAsync(CancellationToken ct);

    /// <summary>
    /// The status when it needs a person's eye: the named CGM is in use and sends no usable readings, or it is not in use
    /// and another CGM is. Null otherwise.
    /// </summary>
    Task<PrimaryCgmStatus?> GetNoticeAsync(CancellationToken ct);

    /// <summary>
    /// Names <paramref name="id"/> the primary, or none with null.
    /// </summary>
    /// <returns>Whether it was named: only a CGM in use today can be.</returns>
    Task<bool> NameAsync(Guid? id, WriteOrigin origin, CancellationToken ct);

    /// <summary>
    /// Ranks the named CGM first again after a write that may have put another before it. Does nothing while the named
    /// CGM is not in use.
    /// </summary>
    /// <returns>The device when it moved, or null.</returns>
    Task<PatientDevice?> KeepFirstAsync(WriteOrigin origin, CancellationToken ct);
}

/// <inheritdoc cref="IPrimaryCgm"/>
internal sealed class PrimaryCgm(
    IPatientDeviceRepository devices,
    DeviceDateClockResolver deviceDates,
    ICategoryReadContext reader,
    ITenantAccessor tenants,
    IServiceProvider services,
    TimeProvider time) : IPrimaryCgm
{
    private const string ShareActor = "share:primary-cgm";

    public Task<Guid?> InUseAsync(CancellationToken ct) =>
        HistoryReadWindow.HeldAsync(this, nameof(InUseAsync), () => ReadInUseAsync(ct));

    private async Task<Guid?> ReadInUseAsync(CancellationToken ct)
    {
        if (reader.IsShare)
        {
            await using var scope = TenantJobScope.Open(services, tenants.Context, ShareActor);
            return await scope.ServiceProvider.GetRequiredService<IPrimaryCgm>().InUseAsync(ct);
        }

        return await devices.GetNamedPrimaryAsync(ct) is { IsDeleted: false, Device: var device } && await IsInUseAsync(device, ct)
            ? device.Id
            : null;
    }

    public async Task<PrimaryCgmStatus> GetStatusAsync(CancellationToken ct)
    {
        var named = await devices.GetNamedPrimaryAsync(ct);
        return named is null ? new PrimaryCgmStatus { CgmsInUse = await CgmsInUseAsync(ct) } : await StatusOfAsync(named.Device, ct);
    }

    public async Task<PrimaryCgmStatus?> GetNoticeAsync(CancellationToken ct)
    {
        if (await devices.GetNamedPrimaryAsync(ct) is not { } named)
            return null;

        var status = await StatusOfAsync(named.Device, ct);
        return status.State == PrimaryCgmState.NotSending
            || (status.State == PrimaryCgmState.NotInUse && status.CgmsInUse.Count > 0)
                ? status
                : null;
    }

    private async Task<PrimaryCgmStatus> StatusOfAsync(PatientDevice named, CancellationToken ct)
    {
        var inUse = await CgmsInUseAsync(ct);
        // Resolved here because the canonical reads depend on this service.
        var canonical = services.GetRequiredService<ICanonicalGlucoseService>();
        return new PrimaryCgmStatus
        {
            PatientDeviceId = named.Id,
            Name = named.DisplayName(),
            CgmsInUse = inUse,
            State = !inUse.Contains(named.Id) ? PrimaryCgmState.NotInUse
                : await canonical.GetPrimaryAsync(time.GetUtcNow().UtcDateTime, ct) is null ? PrimaryCgmState.NotSending
                : PrimaryCgmState.Sending,
        };
    }

    public async Task<bool> NameAsync(Guid? id, WriteOrigin origin, CancellationToken ct)
    {
        if (id is { } named && !(await CgmsInUseAsync(ct)).Contains(named))
            return false;

        await devices.NamePrimaryAsync(id, origin, ct);
        return true;
    }

    public async Task<PatientDevice?> KeepFirstAsync(WriteOrigin origin, CancellationToken ct) =>
        await InUseAsync(ct) is { } id ? await devices.MoveFirstAsync(id, origin, ct) : null;

    private async Task<IReadOnlyList<Guid>> CgmsInUseAsync(CancellationToken ct)
    {
        var inUse = new List<Guid>();
        foreach (var device in await devices.GetAllAsync(ct))
            if (await IsInUseAsync(device, ct))
                inUse.Add(device.Id);
        return inUse;
    }

    private async Task<bool> IsInUseAsync(PatientDevice device, CancellationToken ct)
    {
        if (device is not { DeviceCategory: DeviceCategory.CGM, IsCurrent: true })
            return false;

        // The wearer's day is at most one from the UTC day, so the zone is read only near a start or an end.
        var now = time.GetUtcNow().UtcDateTime;
        var utcDay = DateOnly.FromDateTime(now);
        var before = PatientDeviceUsage.Covers(device, utcDay.AddDays(-1));
        var after = PatientDeviceUsage.Covers(device, utcDay.AddDays(1));
        if (before && after)
            return true;
        if (!before && !after && !PatientDeviceUsage.Covers(device, utcDay))
            return false;
        return PatientDeviceUsage.Covers(device, (await deviceDates.ResolveAsync(ct)).LocalDate(now));
    }
}
