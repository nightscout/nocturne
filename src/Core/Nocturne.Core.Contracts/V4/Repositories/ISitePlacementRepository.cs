using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// The <see cref="SitePlacement"/> records. Whatever writes one, its end is worked out in the same save
/// (<see cref="SiteWear"/>), so a record read back can end where the one written did not.
/// </summary>
public interface ISitePlacementRepository
{
    /// <summary>The live placement of each of <paramref name="deviceEventIds"/> that has one.</summary>
    Task<IReadOnlyList<SitePlacement>> GetLiveByDeviceEventIdsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, CancellationToken ct = default);

    /// <summary>
    /// Writes <paramref name="placed"/>, inserting each with an empty id and updating the stored row of
    /// each other, soft-deletes <paramref name="removed"/>, and touches each device event this reader
    /// can see that one of them belongs to, in one save. The touch moves the event's
    /// <c>sys_updated_at</c>, so v3 history and the treatments' last-modified serve the event again with
    /// its new <c>location</c> and <c>arrow</c>.
    /// </summary>
    Task WriteForDeviceEventsAsync(
        IReadOnlyCollection<SitePlacement> placed, IReadOnlyCollection<SitePlacement> removed, CancellationToken ct = default);

    /// <summary>The live placements <paramref name="query"/> matches, by when they were placed.</summary>
    Task<IReadOnlyList<SitePlacement>> GetAsync(
        SitePlacementQuery query, int limit, int offset, bool descending, CancellationToken ct = default);

    Task<int> CountAsync(SitePlacementQuery query, CancellationToken ct = default);

    Task<SitePlacement?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Stores a new placement. Null when its source already has one.</summary>
    Task<SitePlacement?> CreateAsync(SitePlacement placement, CancellationToken ct = default);

    /// <summary>Changes the stored placement with the id of <paramref name="placement"/>. Null when none has it.</summary>
    Task<SitePlacement?> UpdateAsync(SitePlacement placement, CancellationToken ct = default);

    /// <summary>Deletes a placement, and leaves its source.</summary>
    /// <returns>Whether there was one.</returns>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>The record a placement would belong to, or null when no live one has the id.</summary>
    Task<SiteSourceRecord?> GetSourceAsync(SiteSourceId source, CancellationToken ct = default);

    /// <summary>
    /// The tracker run a site would belong to, with the device event it started with, or null when there is no such run.
    /// </summary>
    Task<SiteRun?> GetRunAsync(Guid trackerInstanceId, CancellationToken ct = default);

    /// <summary>
    /// The device events whose served <c>location</c> a write of <paramref name="placement"/> can change: its own, and
    /// each change that can take it over (<see cref="SiteWear"/>).
    /// </summary>
    Task<IReadOnlyCollection<Guid>> GetEventsServingAsync(SitePlacement placement, CancellationToken ct = default);

    /// <summary>
    /// What each zone was used for up to <paramref name="now"/>, one for each zone and kind, and for injections only
    /// <paramref name="withInjections"/>.
    /// </summary>
    Task<IReadOnlyList<SiteZoneUse>> GetZoneUsesAsync(DateTime now, bool withInjections, CancellationToken ct = default);

    /// <summary>
    /// The running tracker runs of a sensor, site or pod with no open placement of their kind on their device. The
    /// device is that of the event that started the run; for a run whose event names none, any open placement of the
    /// kind counts, and so does one that names no device for every run.
    /// </summary>
    Task<IReadOnlyList<RunWithoutSite>> GetRunsWithoutSiteAsync(CancellationToken ct = default);

    /// <summary>Works out every placement of the tenant again from the stored events. Returns how many changed.</summary>
    Task<int> SettleAllAsync(CancellationToken ct = default);
}

/// <summary>
/// Which placements to read. Each part that is null matches all, but the sites of injections are left out unless
/// <paramref name="WithInjections"/>, whatever the kind.
/// </summary>
public sealed record SitePlacementQuery(
    bool WithInjections,
    SitePlacementKind? Kind = null,
    BodySite? Zone = null,
    DateTime? From = null,
    DateTime? To = null,
    Guid? DeviceEventId = null,
    Guid? BolusId = null,
    Guid? BasalInjectionId = null,
    Guid? TrackerInstanceId = null);

/// <summary>The id of the one record a placement belongs to.</summary>
public readonly record struct SiteSourceId(Guid? DeviceEventId, Guid? BolusId, Guid? BasalInjectionId);

/// <summary>What a placement takes from the record it belongs to.</summary>
/// <param name="Kind">The kind of site the record puts in, or null for one that puts none in.</param>
/// <param name="Timestamp">When it happened.</param>
/// <param name="PatientDeviceId">The registered device it is about.</param>
/// <param name="DataSource">Who sent it.</param>
/// <param name="CorrelationId">The group it is in.</param>
/// <param name="UtcOffset">The offset it was recorded at, in minutes.</param>
public sealed record SiteSourceRecord(
    SitePlacementKind? Kind, DateTime Timestamp, Guid? PatientDeviceId, string? DataSource, Guid? CorrelationId, int? UtcOffset);

/// <summary>What a placement takes from the tracker run it belongs to.</summary>
/// <param name="TrackerInstanceId">The run.</param>
/// <param name="Kind">The kind of site it follows, or null for a tracker that follows none.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="DeviceEventId">The device event that it started with, when that event puts something in.</param>
/// <param name="PatientDeviceId">The registered device of that event.</param>
public sealed record SiteRun(
    Guid TrackerInstanceId, SitePlacementKind? Kind, DateTime StartedAt, Guid? DeviceEventId, Guid? PatientDeviceId);

/// <summary>A running tracker run whose site is not recorded.</summary>
/// <param name="TrackerInstanceId">The run, which a new site names.</param>
/// <param name="Kind">The kind of site it has none of.</param>
public sealed record RunWithoutSite(Guid TrackerInstanceId, SitePlacementKind Kind);
