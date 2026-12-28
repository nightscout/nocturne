using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.Caching;
using Nocturne.Infrastructure.Cache.Abstractions;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A clear that goes straight to <see cref="ICacheService"/> leaves the loads in progress to store what it
/// cleared, so only <see cref="CacheFlights"/> makes one.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CacheClearGuardTests
{
    private const string Flights = "src/API/Nocturne.API/Services/Caching/CacheFlights.cs";
    private static readonly string[] Names = [nameof(ICacheService.RemoveByPatternAsync)];

    private static bool IsStoreClear(ISymbol symbol) =>
        symbol.IsMemberOrImplementation(typeof(ICacheService).FullName!, Names[0]);

    [Fact]
    public void OnlyCacheFlightsClearsTheStore()
    {
        var compilation = RepoCompilation.Under("src");
        var uses = RepoSources.Src.Select(file => compilation.MembersUsing(file, Names, IsStoreClear)).ToList();

        uses.SelectMany(use => use.Unbound).Should().BeEmpty("a clear the scan cannot bind may be the store's");
        uses.SelectMany(use => use.Members).Should().Equal(
            [$"{Flights}: CacheFlights.{nameof(CacheFlights.RemoveByPatternAsync)}"],
            "a clear made anywhere else lets a load in progress cache what the clear removed");
    }

    /// <summary>
    /// What stores in <see cref="IMemoryCache"/> beside <see cref="MemoryCacheLoads"/> keeps values that no write evicts:
    /// each lives to its end, or is removed by the one flow that made it.
    /// </summary>
    [Fact]
    public void OnlyMemoryCacheLoadsEvictsFromOrFillsTheMemoryCacheWithWhatAWriteReplaces()
    {
        string[] names = [nameof(IMemoryCache.Remove), nameof(IMemoryCache.CreateEntry), nameof(CacheExtensions.Set),
            nameof(CacheExtensions.GetOrCreate), nameof(CacheExtensions.GetOrCreateAsync)];
        var compilation = RepoCompilation.Under("src");
        var uses = RepoSources.Src
            .Where(file => file.Path.StartsWith("src/API/", StringComparison.Ordinal))
            .Select(file => compilation.MembersUsing(file, names, symbol =>
                names.Any(name => symbol.IsMemberOrImplementation(typeof(IMemoryCache), name)
                    || symbol.IsMemberOrImplementation(typeof(CacheExtensions), name))))
            .ToList();

        uses.SelectMany(use => use.Unbound).Should().BeEmpty("a call the scan cannot bind may be the memory cache's");
        uses.SelectMany(use => use.Members).Select(use => use.Split(": ")[1]).Should().BeEquivalentTo(
            [
                "MemoryCacheLoads.LoadAsync",
                "MemoryCacheLoads.Evict",
                "TenantCache.GetOrCreateLocalAsync",
                "TenantCache.SetLocal",
                "CareLinkConnectController.Start",
                "CareLinkConnectController.Complete",
                "CareLinkConnectController.Confirm",
                "DatabaseCapacityController.Get",
                "DeviceActionProvider.WithinRateLimit",
                "ScalarAuthProvider.EnsureScalarClientAsync",
                "ScalarAuthProvider.GetDemoBearerTokenAsync",
                "SkippedTreatmentMemo.IsFirst",
            ],
            "a value a write evicts goes through MemoryCacheLoads, or a load in progress stores what the write replaced");
    }
}
