using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.ProfileActivations;

/// <summary>
/// Resolves activations by <see cref="ProfileActivationSelection"/>, and each one's schedule source.
/// Reads go through the <see cref="TenantCacheFamily.ProfileActivations"/> family, which every
/// activation write clears.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout ignores a profile switch older than the profile store document in
/// force (<c>t.mills >= pdataActive.mills</c>, lib/profilefunctions.js), so uploading a new store
/// silently ends a permanent switch. Here a permanent activation runs until another activation
/// supersedes it, whatever the store does after it started.
/// </remarks>
internal sealed class ProfileActivationResolver : IProfileActivationResolver
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(1);
    private const long MillisPerMinute = 60_000;
    private const int MaxActivationsPerRead = 5_000;

    /// <summary>
    /// The largest whole activation (<see cref="SizeOf"/>) the shared cache keeps: several times one with an entry
    /// each half hour in every schedule and the text it was uploaded with. A larger one, or the set a range
    /// applies, which is another set for each range, is kept for its request only.
    /// </summary>
    internal const int MaxCachedSize = 250_000;

    private readonly IProfileActivationRepository _activations;
    private readonly ProfileStoreTimelineSource _stores;
    private readonly ITenantCache _cache;
    private readonly ScheduleConvention _convention;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<Guid, ProfileActivation>> _read = new(StringComparer.Ordinal);

    public ProfileActivationResolver(
        IProfileActivationRepository activations,
        ProfileStoreTimelineSource stores,
        ITenantCache cache,
        ScheduleConvention convention)
    {
        _activations = activations;
        _stores = stores;
        _cache = cache;
        _convention = convention;
    }

    public async Task<ResolvedProfileActivation?> GetAtAsync(long timeMills, CancellationToken ct = default)
    {
        var eligible = await EligibleAsync(timeMills, timeMills, ct);
        return await ResolveOneAsync(ProfileActivationSelection.At(eligible, timeMills), timeMills, ct);
    }

    private async Task<ResolvedProfileActivation?> ResolveOneAsync(
        ProfileActivation? active, long timeMills, CancellationToken ct) =>
        active is null ? null : await ResolveAsync(Whole(await ReadWholeAsync([active], ct), active), timeMills, ct);

    public async Task<ResolvedProfileActivation?> GetPermanentAtAsync(long timeMills, CancellationToken ct = default)
    {
        var eligible = await EligibleAsync(timeMills, timeMills, ct);
        return await ResolveOneAsync(
            ProfileActivationSelection.At([.. eligible.Where(a => !a.IsTemporary)], timeMills), timeMills, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A read that returns <see cref="MaxActivationsPerRead"/> rows may have dropped the oldest, so its
    /// times are split in two and each half read on its own, until each read is whole or spans one minute.
    /// </remarks>
    public async Task<IReadOnlyList<ResolvedProfileActivation?>> GetAtAsync(
        IReadOnlyList<long> timesMills, CancellationToken ct = default)
    {
        var resolved = new ResolvedProfileActivation?[timesMills.Count];
        var order = Enumerable.Range(0, timesMills.Count).OrderBy(i => timesMills[i]).ToArray();
        if (order.Length > 0)
            await ResolveSliceAsync(order);
        return resolved;

        async Task ResolveSliceAsync(ArraySegment<int> slice)
        {
            var (from, to) = (timesMills[slice[0]], timesMills[slice[^1]]);
            var (eligible, complete) = await ReadEligibleAsync(from, to, ct);
            if (!complete && MinuteOf(from) != MinuteOf(to))
            {
                var half = slice.Count / 2;
                await ResolveSliceAsync(slice[..half]);
                await ResolveSliceAsync(slice[half..]);
                return;
            }

            var active = slice.Select(i => (Index: i, Active: ProfileActivationSelection.At(eligible, timesMills[i])))
                .Where(at => at.Active is not null)
                .ToList();
            var whole = await ReadWholeAsync(active.Select(at => at.Active!), ct);
            foreach (var (i, activation) in active)
                resolved[i] = await ResolveAsync(Whole(whole, activation!), timesMills[i], ct);
        }
    }

    public async Task<IReadOnlyList<ResolvedProfileSegment>> GetRangeAsync(
        long fromMills, long toMills, CancellationToken ct = default)
    {
        if (toMills <= fromMills)
            return [];

        var eligible = await EligibleAsync(fromMills, toMills, ct);
        var stores = await _stores.GetAsync(ct);
        var segments = new List<ResolvedProfileSegment>();
        var stretches = ProfileActivationSelection.Segments(eligible, fromMills, toMills);
        var whole = await ReadWholeAsync(stretches.Select(s => s.Active), ct);
        foreach (var (start, end, selected) in stretches)
        {
            var activation = Whole(whole, selected);
            var from = start;
            var active = await ResolveAsync(activation, start, ct);
            foreach (var change in stores.ChangesWithin(start, end))
            {
                var next = await ResolveAsync(activation, change, ct);
                if (next.Source == active.Source)
                    continue;
                segments.Add(new ResolvedProfileSegment(from, change, active));
                (from, active) = (change, next);
            }

            segments.Add(new ResolvedProfileSegment(from, end, active));
        }

        return segments;
    }

    /// <summary>
    /// The activations of <paramref name="selected"/> with their snapshots, by id. They are read apart from the
    /// selection, whose reads hold every activation of a stretch, applied or not.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, ProfileActivation>> ReadWholeAsync(
        IEnumerable<ProfileActivation> selected, CancellationToken ct)
    {
        var wanted = selected.DistinctBy(a => a.Id).OrderBy(a => a.Id).ToArray();
        var ids = wanted.Select(a => a.Id).ToArray();
        if (ids.Length == 0)
            return new Dictionary<Guid, ProfileActivation>();

        // The stamps are in it, so a request that writes an activation reads that one again.
        var key = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(
            wanted.Select(a => (a.Id, a.ModifiedAt.Ticks)).ToArray().AsSpan())));
        if (_read.TryGetValue(key, out var held))
            return held;

        var rows = ids.Length == 1
            ? await _cache.GetOrSetAsync($"{TenantCacheFamily.ProfileActivations}:whole:{key}", ReadOneAsync, ct)
            : await ReadAsync();
        return _read[key] = rows.ToDictionary(a => a.Id);

        async Task<ProfileActivation[]> ReadAsync() => [.. await _activations.GetByIdsAsync(ids, ct)];

        async Task<CacheResult<ProfileActivation[]>> ReadOneAsync()
        {
            var read = await ReadAsync();
            return new CacheResult<ProfileActivation[]>(read, read.Sum(SizeOf) <= MaxCachedSize ? Ttl : null);
        }
    }

    /// <summary>About how many characters <paramref name="activation"/> is as JSON.</summary>
    private static long SizeOf(ProfileActivation activation)
    {
        const int entrySize = 50;
        var entries = activation.Snapshot is { } snapshot
            ? (snapshot.Basal?.Count ?? 0) + (snapshot.CarbRatio?.Count ?? 0) + (snapshot.Sensitivity?.Count ?? 0) + (snapshot.Targets?.Count ?? 0)
            : 0;
        return (long)entries * entrySize
            + (activation.AdditionalProperties ?? []).Sum(field => (long)field.Key.Length + (field.Value?.ToString()?.Length ?? 0));
    }

    /// <remarks>One deleted since the selection was read is answered as selected, without a snapshot.</remarks>
    private static ProfileActivation Whole(IReadOnlyDictionary<Guid, ProfileActivation> whole, ProfileActivation selected) =>
        whole.GetValueOrDefault(selected.Id, selected);

    private async Task<List<ProfileActivation>> EligibleAsync(long fromMills, long toMills, CancellationToken ct) =>
        (await ReadEligibleAsync(fromMills, toMills, ct)).Eligible;

    /// <remarks>
    /// The read covers whole minutes around [<paramref name="fromMills"/>, <paramref name="toMills"/>], so
    /// lookups and ranges that differ only within a minute share one cached read.
    /// </remarks>
    /// <returns>The eligible activations, and whether the read held every row, short of its cap.</returns>
    private async Task<(List<ProfileActivation> Eligible, bool Whole)> ReadEligibleAsync(
        long fromMills, long toMills, CancellationToken ct)
    {
        var readFrom = MinuteOf(fromMills);
        var readTo = MinuteOf(toMills) + MillisPerMinute;
        // A history window holds what these read, and would fill the cache with an entry for each minute of it.
        var rows = HistoryReadWindow.Current is not null
            ? await ReadRowsAsync()
            : await _cache.GetOrSetAsync(
                $"{TenantCacheFamily.ProfileActivations}:{readFrom}:{readTo}", ReadRowsAsync, Ttl, ct);
        const string sourcesKey = $"{TenantCacheFamily.ProfileActivations}:effective-sources";
        var effectiveSources = await HistoryReadWindow.HeldAsync(
            this, sourcesKey, () => _cache.GetOrSetAsync(
                sourcesKey,
                async () => (await _activations.GetEffectiveSourcesAsync(ct))
                    .GroupBy(s => ProfileActivationSource.KeyOf(s.DataSource, s.App, s.EnteredBy), StringComparer.Ordinal)
                    .Select(g => new FirstEffective(g.Key, g.Min(s => s.FirstStart.ToMills())))
                    .ToArray(),
                Ttl, ct));

        return (ProfileActivationSelection.Eligible(
            rows, effectiveSources.ToDictionary(s => s.Source, s => s.Mills, StringComparer.Ordinal)),
            rows.Length < MaxActivationsPerRead);

        async Task<ProfileActivation[]> ReadRowsAsync() =>
            [.. await _activations.GetOverlappingWithoutSnapshotsAsync(
                readFrom.ToUtcDateTime(), readTo.ToUtcDateTime(), MaxActivationsPerRead, ct)];
    }

    /// <summary>When the activations of <paramref name="Source"/> first reported what its pump runs.</summary>
    internal sealed record FirstEffective(string Source, long Mills);

    private async Task<ResolvedProfileActivation> ResolveAsync(
        ProfileActivation activation, long atMills, CancellationToken ct)
    {
        var name = activation.BaseProfileName;
        var snapshot = activation.Snapshot is { HasSchedules: true } schedules ? schedules : null;
        var scaling = _convention.AdjustmentOf(activation);

        if (snapshot is { HasEverySchedule: true } && activation.SnapshotIsCustomized)
            return new ResolvedProfileActivation(activation, name, ProfileScheduleSource.CustomizedSnapshot, snapshot, null);

        if (snapshot is { HasEverySchedule: true } && ProfileActivationSource.IsNative(activation))
            return new ResolvedProfileActivation(activation, name, ProfileScheduleSource.BaseSnapshot, snapshot, scaling);

        // A snapshot missing a kind of schedule gives way to the stored profile, which has every kind.
        if (snapshot is not null && !(await _stores.GetAsync(ct)).Holds(name, atMills))
            return activation.SnapshotIsCustomized
                ? new ResolvedProfileActivation(activation, name, ProfileScheduleSource.CustomizedSnapshot, snapshot, null)
                : new ResolvedProfileActivation(activation, name, ProfileScheduleSource.BaseSnapshot, snapshot, scaling);

        return new ResolvedProfileActivation(activation, name, ProfileScheduleSource.ProfileStore, null, scaling);
    }

    private static long MinuteOf(long mills) =>
        Math.DivRem(mills, MillisPerMinute, out var rem) * MillisPerMinute - (rem < 0 ? MillisPerMinute : 0);
}
