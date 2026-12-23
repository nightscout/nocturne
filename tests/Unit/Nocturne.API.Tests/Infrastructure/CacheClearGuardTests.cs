using Microsoft.CodeAnalysis;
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
        symbol.IsMember(typeof(ICacheService).FullName!, Names[0])
        || symbol.IsMember("Nocturne.Infrastructure.Cache.Services.MemoryCacheService", Names[0]);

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
}
