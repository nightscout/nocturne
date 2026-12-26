using Nocturne.API.Services.Caching;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Profiles.Resolvers;

internal readonly record struct VersionSlice<TRecord>(long StartMills, long EndMills, TRecord Version);

/// <summary>
/// Caches every stored version of a profile's schedule in <see cref="ITenantCache"/> under
/// <see cref="TenantCacheFamily.ProfileVersions"/>, which every write of a profile-scoped model clears,
/// and picks the version active at the asked time from the cached list, so the answer never depends
/// on which time was looked up first. The patient's timezone, which the resolvers read beside them, is
/// cached the same way under <see cref="TenantCacheFamily.PatientRecord"/>.
/// </summary>
internal sealed class ProfileVersionCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);

    private readonly ITenantCache _cache;
    private Dictionary<string, object>? _scopeLoads;

    public ProfileVersionCache(ITenantCache cache)
    {
        _cache = cache;
    }

    /// <summary>
    /// Makes every later read of this scope load from the repository, once per profile and record type
    /// for the life of the scope (the patient's timezone once), and leaves the cache alone. For a scope
    /// that persists what it computes from the versions and so cannot take a value cached before a write
    /// that another API process made, which clears only its own cache; the scope opens after the write, so
    /// what it loads cannot predate it.
    /// </summary>
    public void ReadUncached() => _scopeLoads ??= [];

    /// <summary>The version in force at <paramref name="timestamp"/>; see <see cref="ActiveAt{TRecord}"/>.</summary>
    public async Task<TRecord?> GetActiveAtAsync<TRecord>(
        IProfileScopedRepository<TRecord> repo,
        string profileName,
        DateTime timestamp,
        CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped =>
        ActiveAt(await GetVersionsAsync(repo, profileName, ct), timestamp);

    /// <summary>Every stored version of <paramref name="profileName"/>, newest first.</summary>
    public Task<TRecord[]> GetVersionsAsync<TRecord>(
        IProfileScopedRepository<TRecord> repo,
        string profileName,
        CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped =>
        ReadAsync(Key<TRecord>(profileName), () => LoadAsync(repo, profileName, ct), ct);

    /// <summary>
    /// <see cref="GetVersionsAsync{TRecord}"/> of each profile <paramref name="spans"/> read, by name: each profile is
    /// read once, also for a reader without a cache partition.
    /// </summary>
    public async Task<Dictionary<string, TRecord[]>> GetVersionsByProfileAsync<TRecord>(
        IProfileScopedRepository<TRecord> repo,
        IEnumerable<ProfileSpan> spans,
        CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped
    {
        // Sequential: see INocturneDbContextFactory.
        var versions = new Dictionary<string, TRecord[]>(StringComparer.Ordinal);
        foreach (var name in spans.Select(s => s.ProfileName).Distinct(StringComparer.Ordinal))
            versions[name] = await GetVersionsAsync(repo, name, ct);
        return versions;
    }

    /// <summary>
    /// The patient's own timezone, which takes precedence over every profile's; null when the record holds
    /// none. Cached under <see cref="TenantCacheFamily.PatientRecord"/>, which every change of it clears.
    /// </summary>
    public async Task<string?> GetPatientTimezoneAsync(IPatientRecordRepository patientRecords, CancellationToken ct) =>
        (await ReadAsync(
            PatientTimezoneKey, async () => new PatientTimezone((await patientRecords.GetAsync(ct))?.Timezone), ct))
        .Timezone;

    private Task<T> ReadAsync<T>(string key, Func<Task<T>> load, CancellationToken ct)
        where T : class =>
        _scopeLoads is not null ? LoadOnce(key, load)
        : HistoryReadWindow.HeldAsync(this, key, () => _cache.GetOrSetAsync(key, load, Ttl, ct));

    private Task<T> LoadOnce<T>(string key, Func<Task<T>> load)
    {
        if (_scopeLoads!.TryGetValue(key, out var loaded))
            return (Task<T>)loaded;

        var started = load();
        _scopeLoads[key] = started;
        return started;
    }

    private sealed record PatientTimezone(string? Timezone);

    private static readonly string PatientTimezoneKey = $"{TenantCacheFamily.PatientRecord}:timezone";

    private static string Key<TRecord>(string profileName) =>
        $"{TenantCacheFamily.ProfileVersions}:{typeof(TRecord).Name}:{profileName}";

    private static async Task<TRecord[]> LoadAsync<TRecord>(
        IProfileScopedRepository<TRecord> repo, string profileName, CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped =>
        (await repo.GetByProfileNameAsync(profileName, ct))
            .OrderByDescending(v => v.Timestamp)
            .ToArray();

    /// <summary>
    /// The newest of <paramref name="newestFirst"/> at-or-before <paramref name="timestamp"/>; before the
    /// first, what <see cref="BeforeFirst{TRecord}"/> reads. Times compare by the millisecond, as
    /// <see cref="Slice{TRecord}"/> cuts, so a slice's start reads the version that starts it.
    /// </summary>
    public static TRecord? ActiveAt<TRecord>(TRecord[] newestFirst, DateTime timestamp)
        where TRecord : class, IV4Record =>
        InForceAt(newestFirst, timestamp.ToMills());

    private static TRecord? InForceAt<TRecord>(TRecord[] newestFirst, long mills)
        where TRecord : class, IV4Record =>
        newestFirst.FirstOrDefault(v => v.Timestamp.ToMills() <= mills) ?? BeforeFirst(newestFirst);

    /// <summary>
    /// The version a time before every version reads: the newest, as Nightscout reads its newest profile document
    /// (<c>data[0]</c>). A profile that a person entered here reads its first version instead, so an edit of it,
    /// which applies from now, does not change the time before the person entered it.
    /// </summary>
    private static TRecord? BeforeFirst<TRecord>(TRecord[] newestFirst)
        where TRecord : class, IV4Record =>
        newestFirst.LastOrDefault() is { DataSource: DataSources.ManualEntry } first ? first : newestFirst.FirstOrDefault();

    /// <summary>
    /// The version <see cref="ActiveAt{TRecord}"/> picks, read from <paramref name="repo"/> without the cache.
    /// </summary>
    public static async Task<TRecord?> ReadActiveAtAsync<TRecord>(
        IProfileScopedRepository<TRecord> repo, string profileName, DateTime timestamp, CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped =>
        ActiveAt(await LoadAsync(repo, profileName, ct), timestamp);

    /// <summary>
    /// <c>[fromMills, toMills)</c> cut at every start of <paramref name="newestFirst"/> inside it, each
    /// slice with the version in force at its start, as <see cref="ActiveAt{TRecord}"/> reads one time. Empty when
    /// there is no version or no time.
    /// </summary>
    public static IEnumerable<VersionSlice<TRecord>> Slice<TRecord>(
        TRecord[] newestFirst, long fromMills, long toMills)
        where TRecord : class, IV4Record
    {
        if (toMills <= fromMills || newestFirst.Length == 0)
            yield break;

        var start = fromMills;
        var cuts = newestFirst
            .Select(v => v.Timestamp.ToMills())
            .Where(t => t > fromMills && t < toMills)
            .Distinct()
            .Order()
            .Append(toMills);
        foreach (var cut in cuts)
        {
            yield return new VersionSlice<TRecord>(start, cut, InForceAt(newestFirst, start)!);
            start = cut;
        }
    }
}
