using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Profiles;

/// <inheritdoc cref="ProfileOrigins"/>
public interface IProfileOrigins
{
    /// <summary>The origin of every stored profile, by name.</summary>
    Task<IReadOnlyDictionary<string, ProfileOrigin>> ReadAllAsync(CancellationToken ct);

    /// <summary>The origin of <paramref name="profileName"/>, which is <see cref="TherapySource.None"/> when it is not stored.</summary>
    Task<ProfileOrigin> OfAsync(string profileName, CancellationToken ct);
}

/// <summary>
/// Decides who a stored profile belongs to: the one rule for whether its values can be changed in Nocturne.
/// </summary>
/// <remarks>
/// <para>
/// A profile is what its newest settings row says. It is <see cref="TherapySource.Entered"/> when that row was
/// written by hand (<see cref="DataSources.ManualEntry"/>), <see cref="TherapySource.Imported"/> when the row was
/// created while a migration run of this tenant was going, and <see cref="TherapySource.Synced"/> otherwise.
/// </para>
/// <para>
/// An app may date a profile when it was made. So a profile entered by hand becomes the app's as soon as an app
/// sends one of the same name directly, whatever its date. While the hand-entered version is the newer dated one,
/// it stays the one that is read (<see cref="ProfileOrigin.ValuesEnteredHere"/>).
/// </para>
/// <para>
/// An uploaded profile's last update is the newest time any of its rows starts. For one an app sends directly,
/// the time its rows arrived or changed counts too, since an app may send a profile dated when it was made. A
/// connector's first sync and an import bring old profiles, so for those an arrival is not an update; a change
/// of a stored schedule still is one for a connector. A settings row's own change does not count: moving the
/// default flag makes one. Nor does a correction a person made of values in the wrong unit
/// (<see cref="CorrectedHereKey"/>).
/// </para>
/// </remarks>
internal sealed class ProfileOrigins(INocturneDbContextFactory contexts, TimeProvider time) : IProfileOrigins
{
    /// <summary>How long after a row was created a change of it is still the write that created it.</summary>
    private static readonly TimeSpan SameWrite = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The additional property of an uploaded schedule whose values a person corrected in place. The app's next
    /// write of the row replaces it.
    /// </summary>
    public const string CorrectedHereKey = "correctedHere";

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, ProfileOrigin>> ReadAllAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await ReadAsync(db, null, ct);
    }

    /// <inheritdoc />
    public async Task<ProfileOrigin> OfAsync(string profileName, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await OfAsync(db, profileName, ct);
    }

    /// <summary>As the other overload, on a context a write holds its lock on.</summary>
    public async Task<ProfileOrigin> OfAsync(NocturneDbContext db, string profileName, CancellationToken ct) =>
        (await ReadAsync(db, profileName, ct)).GetValueOrDefault(profileName)
        ?? new ProfileOrigin { ProfileName = profileName, Source = TherapySource.None };

    private async Task<IReadOnlyDictionary<string, ProfileOrigin>> ReadAsync(
        NocturneDbContext db, string? profileName, CancellationToken ct)
    {
        var newest = await db.TherapySettings.AsNoTracking()
            .Where(t => profileName == null || t.ProfileName == profileName)
            .GroupBy(t => t.ProfileName)
            .Select(g => g.OrderByDescending(t => t.Timestamp).ThenByDescending(t => t.Id).First())
            .ToListAsync(ct);

        var entered = newest.Where(t => t.DataSource == DataSources.ManualEntry).Select(t => t.ProfileName).ToList();
        var overEntered = entered.Count == 0
            ? []
            : await db.TherapySettings.AsNoTracking()
                .Where(t => entered.Contains(t.ProfileName) && t.DataSource == null)
                .ToListAsync(ct);
        var runs = entered.Count == newest.Count && overEntered.Count == 0
            ? []
            : await db.MigrationRuns.AsNoTracking()
                .Where(r => r.TenantId == db.TenantId)
                .Select(r => new ValueTuple<DateTime?, DateTime?>(r.StartedAt, r.CompletedAt))
                .ToListAsync(ct);

        // In force, by who wrote it last: a direct upload that arrived after the hand-entered row.
        var owners = newest.Select(t => t.DataSource != DataSources.ManualEntry
                ? t
                : overEntered
                    .Where(u => u.ProfileName == t.ProfileName && u.SysCreatedAt > t.SysCreatedAt && !IsImported(u, runs))
                    .MaxBy(u => u.SysCreatedAt) ?? t)
            .ToList();
        var schedules = owners.All(t => t.DataSource == DataSources.ManualEntry)
            ? []
            : await ScheduleStampsAsync(db, profileName, ct);

        return owners.ToDictionary(
            t => t.ProfileName,
            t => Of(t, runs, schedules) with
            {
                ValuesEnteredHere = newest.Any(n => n.ProfileName == t.ProfileName && n.DataSource == DataSources.ManualEntry),
            },
            StringComparer.Ordinal);
    }

    private static bool IsImported(
        TherapySettingsEntity settings, IReadOnlyList<(DateTime? StartedAt, DateTime? CompletedAt)> runs) =>
        !settings.IsExternallyManaged && runs.Any(r =>
            r.StartedAt <= settings.SysCreatedAt && (r.CompletedAt is null || settings.SysCreatedAt <= r.CompletedAt));

    private ProfileOrigin Of(
        TherapySettingsEntity settings,
        IReadOnlyList<(DateTime? StartedAt, DateTime? CompletedAt)> runs,
        IReadOnlyList<ScheduleStamps> schedules)
    {
        if (settings.DataSource == DataSources.ManualEntry)
            return new ProfileOrigin { ProfileName = settings.ProfileName, Source = TherapySource.Entered };

        var imported = IsImported(settings, runs);
        var direct = !imported && settings.DataSource is null;

        var updates = new List<DateTime> { settings.Timestamp };
        if (direct)
            updates.Add(settings.SysCreatedAt);
        foreach (var schedule in schedules.Where(s => s.ProfileName == settings.ProfileName))
        {
            updates.Add(schedule.Timestamp);
            if (direct)
                updates.Add(schedule.CreatedAt);
            if (!imported && !schedule.CorrectedHere && schedule.UpdatedAt - schedule.CreatedAt > SameWrite)
                updates.Add(schedule.UpdatedAt);
        }

        var last = updates.Max();
        return new ProfileOrigin
        {
            ProfileName = settings.ProfileName,
            Source = imported ? TherapySource.Imported : TherapySource.Synced,
            SourceName = imported ? null : AppOf(settings),
            LastUpdate = last,
            UpdatedRecently = last >= time.GetUtcNow().UtcDateTime - ProfileOrigin.RecentUpdateWindow,
        };
    }

    /// <summary>
    /// The app to change the profile in: the brand of the source that sent it, or, for one that Nightscout or another
    /// Nocturne passed on, the app that entered it there.
    /// </summary>
    private static string? AppOf(TherapySettingsEntity settings)
    {
        var brand = settings.DataSource is { } source ? DataSourceService.BrandOf(source) : null;
        var enteredBy = settings.EnteredBy ?? settings.Device;
        return DataSources.IsNightscoutConnector(settings.DataSource) || settings.DataSource == DataSources.NocturneRemoteConnector
            ? enteredBy ?? brand
            : brand ?? enteredBy;
    }

    private sealed record ScheduleStamps(string ProfileName, DateTime Timestamp, DateTime CreatedAt, DateTime UpdatedAt, string? AdditionalPropertiesJson)
    {
        public bool CorrectedHere =>
            AdditionalPropertiesJson is { } json
            && JsonNode.Parse(json) is JsonObject properties
            && properties.ContainsKey(CorrectedHereKey);
    }

    /// <summary>The newest version of each kind of schedule, of each profile.</summary>
    private static async Task<IReadOnlyList<ScheduleStamps>> ScheduleStampsAsync(
        NocturneDbContext db, string? profileName, CancellationToken ct)
    {
        async Task<List<ScheduleStamps>> Of<TEntity>() where TEntity : V4TimeSeriesEntityBase, IProfileScopedEntity =>
            await db.Set<TEntity>().AsNoTracking()
                .Where(s => (profileName == null || s.ProfileName == profileName) && s.DataSource != DataSources.ManualEntry)
                .GroupBy(s => s.ProfileName)
                .Select(g => g.OrderByDescending(s => s.Timestamp).ThenByDescending(s => s.Id)
                    .Select(s => new ScheduleStamps(
                        s.ProfileName, s.Timestamp, s.SysCreatedAt, s.SysUpdatedAt,
                        s.AdditionalPropertiesJson))
                    .First())
                .ToListAsync(ct);

        return
        [
            .. await Of<BasalScheduleEntity>(), .. await Of<CarbRatioScheduleEntity>(),
            .. await Of<SensitivityScheduleEntity>(), .. await Of<TargetRangeScheduleEntity>(),
        ];
    }
}
