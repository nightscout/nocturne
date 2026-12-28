using System.Runtime.CompilerServices;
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

    private readonly IProfileActivationRepository _activations;
    private readonly ProfileStoreTimelineSource _stores;
    private readonly ITenantCache _cache;

    public ProfileActivationResolver(
        IProfileActivationRepository activations,
        ProfileStoreTimelineSource stores,
        ITenantCache cache)
    {
        _activations = activations;
        _stores = stores;
        _cache = cache;
    }

    public async Task<ResolvedProfileActivation?> GetAtAsync(long timeMills, CancellationToken ct = default)
    {
        var eligible = await EligibleAsync(timeMills, timeMills, ct);
        return ProfileActivationSelection.At(eligible, timeMills) is { } active
            ? await ResolveAsync(active, timeMills, ct)
            : null;
    }

    public async Task<ResolvedProfileActivation?> GetPermanentAtAsync(long timeMills, CancellationToken ct = default)
    {
        var eligible = await EligibleAsync(timeMills, timeMills, ct);
        return ProfileActivationSelection.At([.. eligible.Where(a => !a.IsTemporary)], timeMills) is { } active
            ? await ResolveAsync(active, timeMills, ct)
            : null;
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
            var (eligible, whole) = await ReadEligibleAsync(from, to, ct);
            if (!whole && MinuteOf(from) != MinuteOf(to))
            {
                var half = slice.Count / 2;
                await ResolveSliceAsync(slice[..half]);
                await ResolveSliceAsync(slice[half..]);
                return;
            }

            foreach (var i in slice)
            {
                resolved[i] = ProfileActivationSelection.At(eligible, timesMills[i]) is { } active
                    ? await ResolveAsync(active, timesMills[i], ct)
                    : null;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// As for many times, a read that may have dropped the oldest is split in two. The parts are not cached: a long
    /// history would be held whole there. A part that as many activations cover from end to end as one read holds is
    /// answered from the newest of them, since no smaller part has fewer.
    /// </remarks>
    public async IAsyncEnumerable<ResolvedProfileSegment> GetRangeAsync(
        long fromMills, long toMills, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (toMills <= fromMills)
            yield break;

        var stores = await _stores.GetAsync(ct);
        ResolvedProfileSegment? last = null;
        await foreach (var (start, end, activation) in PartsAsync(fromMills, toMills, ct))
        {
            long[] cuts = [start, .. stores.ChangesWithin(start, end), end];
            foreach (var (from, to) in cuts.Zip(cuts.Skip(1)))
            {
                var active = await ResolveAsync(activation, from, ct);
                if (last?.EndMills == from && last.Active.Activation.Id == activation.Id && last.Active.Source == active.Source)
                {
                    last = last with { EndMills = to };
                    continue;
                }

                if (last is not null)
                    yield return last;
                last = new ResolvedProfileSegment(from, to, active);
            }
        }

        if (last is not null)
            yield return last;
    }

    /// <summary>
    /// <see cref="ProfileActivationSelection.Segments"/> of the range, one part of it after another. An activation that
    /// applies over a join of two parts is given once for each.
    /// </summary>
    private async IAsyncEnumerable<(long Start, long End, ProfileActivation Active)> PartsAsync(
        long fromMills, long toMills, [EnumeratorCancellation] CancellationToken ct)
    {
        var (whole, isWhole) = await ReadEligibleAsync(fromMills, toMills, ct);
        if (isWhole)
        {
            foreach (var segment in ProfileActivationSelection.Segments(whole, fromMills, toMills))
                yield return segment;
            yield break;
        }

        var sources = await FirstEffectivesAsync(ct);
        var parts = new Stack<(long From, long To)>([(fromMills, toMills)]);
        while (parts.TryPop(out var part))
        {
            // Up to the last instant a stored time can have before the end.
            var (from, end) = (part.From.ToUtcDateTime(), part.To.ToUtcDateTime());
            var rows = await _activations.GetOverlappingAsync(from, end.AddMicroseconds(-1), MaxActivationsPerRead, ct);
            if (rows.Count >= MaxActivationsPerRead && part.To - part.From > 1
                && rows.Any(row => row.StartTimestamp > from || row.EndTimestamp < end))
            {
                // Half of what was read, so a long time with nothing in it costs no read of its own.
                var middle = rows[rows.Count / 2].Mills;
                if (middle <= part.From || middle >= part.To)
                    middle = part.From + (part.To - part.From) / 2;
                parts.Push((middle, part.To));
                parts.Push((part.From, middle));
                continue;
            }

            foreach (var segment in ProfileActivationSelection.Segments(
                ProfileActivationSelection.Eligible(rows, sources), part.From, part.To))
                yield return segment;
        }
    }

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
        return (ProfileActivationSelection.Eligible(rows, await FirstEffectivesAsync(ct)), rows.Length < MaxActivationsPerRead);

        async Task<ProfileActivation[]> ReadRowsAsync() =>
            [.. await _activations.GetOverlappingAsync(
                readFrom.ToUtcDateTime(), readTo.ToUtcDateTime(), MaxActivationsPerRead, ct)];
    }

    /// <summary>When each source that has reported what its pump runs first did.</summary>
    private async Task<IReadOnlyDictionary<string, long>> FirstEffectivesAsync(CancellationToken ct)
    {
        const string sourcesKey = $"{TenantCacheFamily.ProfileActivations}:effective-sources";
        var effectiveSources = await HistoryReadWindow.HeldAsync(
            this, sourcesKey, () => _cache.GetOrSetAsync(
                sourcesKey,
                async () => (await _activations.GetEffectiveSourcesAsync(ct))
                    .GroupBy(s => ProfileActivationSource.KeyOf(s.DataSource, s.App, s.EnteredBy), StringComparer.Ordinal)
                    .Select(g => new FirstEffective(g.Key, g.Min(s => s.FirstStart.ToMills())))
                    .ToArray(),
                Ttl, ct));
        return effectiveSources.ToDictionary(s => s.Source, s => s.Mills, StringComparer.Ordinal);
    }

    /// <summary>When the activations of <paramref name="Source"/> first reported what its pump runs.</summary>
    internal sealed record FirstEffective(string Source, long Mills);

    private async Task<ResolvedProfileActivation> ResolveAsync(
        ProfileActivation activation, long atMills, CancellationToken ct)
    {
        var name = activation.BaseProfileName;
        var snapshot = activation.Snapshot is { HasSchedules: true } schedules ? schedules : null;
        var scaling = CircadianAdjustment.Of(activation);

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
