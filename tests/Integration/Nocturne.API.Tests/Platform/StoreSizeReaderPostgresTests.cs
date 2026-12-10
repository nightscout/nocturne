using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Integration.Tests.Platform;

[Trait("Category", "Integration")]
public sealed class StoreSizeReaderPostgresTests(StoreSizePostgresFixture fixture)
    : IClassFixture<StoreSizePostgresFixture>
{
    private const int LargeRows = StoreSizePostgresFixture.LargeRows;
    private const int SmallRows = StoreSizePostgresFixture.SmallRows;

    private ServiceProvider _provider => fixture.Provider;
    private Guid _large => fixture.Large;
    private Guid _small => fixture.Small;

    [Fact]
    public async Task EachTenantsEstimateReflectsItsOwnRows_AndNeitherIsTheDatabaseTotal()
    {
        await using var scope = _provider.CreateAsyncScope();
        var reader = ReaderIn(scope, out _);

        var large = await reader.EstimateAsync(_large);
        var small = await reader.EstimateAsync(_small);
        var database = await reader.ReadDatabaseSizeAsync();

        (large.DataSize + large.IndexSize).Should().BeGreaterThan(0);
        (small.DataSize + small.IndexSize).Should().BeGreaterThan(0);
        (large.DataSize + large.IndexSize).Should().BeGreaterThan(small.DataSize + small.IndexSize);
        (large.DataSize + large.IndexSize).Should().BeLessThan(database.TotalBytes);
        (large.DataSize + large.IndexSize + small.DataSize + small.IndexSize).Should().BeLessThan(database.TotalBytes);

        var stepCounts = await fixture.RelationBytesAsync("step_counts");
        var share = (double)(LargeRows - SmallRows) / (LargeRows + SmallRows);
        ((large.DataSize + large.IndexSize) - (small.DataSize + small.IndexSize))
            .Should().BeCloseTo((long)(stepCounts * share), 2048,
                "the tenants differ only in step_counts, by the difference of their shares of it");

        large.Collections.Should().BeGreaterThan(50);
        large.Indexes.Should().BeGreaterThanOrEqualTo(large.Collections);
    }

    [Fact]
    public async Task ATableWithNoUsableRowEstimate_IsAttributedWholeToTheTenant()
    {
        await using var scope = _provider.CreateAsyncScope();
        var reader = ReaderIn(scope, out _);
        var stepCounts = await fixture.RelationBytesAsync("step_counts");
        (await fixture.ReltuplesAsync("step_counts")).Should().BeApproximately(
            LargeRows + SmallRows, 50, "step_counts has a stale row estimate, so the edit below would change nothing or be measured against the wrong total");
        var before = await reader.EstimateAsync(_small);

        await NpgsqlTestCommands.ExecuteAsync(fixture.SuperuserConnectionString, "UPDATE pg_class SET reltuples = -1 WHERE relname = 'step_counts'");
        DbStats after;
        try
        {
            after = await reader.EstimateAsync(_small);
            (await fixture.ReltuplesAsync("step_counts")).Should().Be(
                -1, "the edit to step_counts' row estimate was undone before it was read, as an analyze of the table would");
        }
        finally
        {
            await NpgsqlTestCommands.ExecuteAsync(fixture.SuperuserConnectionString, "ANALYZE step_counts");
        }

        var proportional = (long)(stepCounts * ((double)SmallRows / (LargeRows + SmallRows)));
        ((after.DataSize + after.IndexSize) - (before.DataSize + before.IndexSize))
            .Should().BeCloseTo(stepCounts - proportional, 2048);
    }

    [Fact]
    public async Task ReadAsync_EstimatesTheScopesTenant_ThroughTheCache()
    {
        await using var scope = _provider.CreateAsyncScope();
        SetTenant(scope, _large);
        var reader = ReaderIn(scope, out var cache);

        DbStats? stored = null;
        cache
            .Setup(x => x.GetOrSetAsync(It.IsAny<string>(), It.IsAny<Func<Task<DbStats>>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, Func<Task<DbStats>> factory, TimeSpan _, CancellationToken _) => stored = await factory());

        var viaCache = await reader.ReadAsync();

        var large = await reader.EstimateAsync(_large);
        var small = await reader.EstimateAsync(_small);
        var largeBytes = large.DataSize + large.IndexSize;
        var smallBytes = small.DataSize + small.IndexSize;
        viaCache.Should().BeSameAs(stored);
        (viaCache.DataSize + viaCache.IndexSize).Should().BeCloseTo(
            largeBytes,
            (ulong)((largeBytes - smallBytes) / 2),
            "the cached estimate is the scope's tenant's, not the smaller tenant's");
        cache.Verify(
            x => x.GetOrSetAsync(It.IsAny<string>(), It.IsAny<Func<Task<DbStats>>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AHistoryClampedReader_GetsZero_AndLeavesTheCacheUntouched()
    {
        await using var scope = _provider.CreateAsyncScope();
        SetTenant(scope, _large);
        scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        var reader = ReaderIn(scope, out var cache);

        (await reader.ReadAsync()).Should().BeEquivalentTo(new DbStats());
        cache.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APublicShare_GetsZero_AndLeavesTheCacheUntouched(bool fullHistory)
    {
        await using var scope = _provider.CreateAsyncScope();
        SetTenant(scope, _large);
        var read = scope.ServiceProvider.GetRequiredService<ICategoryReadContext>();
        read.MarkShare();
        read.SetVisibleCategories("stepcount.read");
        read.SetFullHistory(fullHistory);
        var reader = ReaderIn(scope, out var cache);

        (await reader.ReadAsync()).Should().BeEquivalentTo(new DbStats());
        cache.VerifyNoOtherCalls();
    }

    private static void SetTenant(AsyncServiceScope scope, Guid tenant) =>
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>()
            .SetTenant(new TenantContext(tenant, "t", "T", true, false));

    private StoreSizeReader ReaderIn(AsyncServiceScope scope, out Mock<ITenantCache> cache)
    {
        var services = scope.ServiceProvider;
        cache = new Mock<ITenantCache>();
        cache
            .Setup(x => x.GetOrSetAsync(It.IsAny<string>(), It.IsAny<Func<Task<DbStats>>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Func<Task<DbStats>> factory, TimeSpan _, CancellationToken _) => factory());

        return new StoreSizeReader(
            services.GetRequiredService<INocturneDbContextFactory>(),
            cache.Object,
            services.GetRequiredService<ICategoryReadContext>(),
            services.GetRequiredService<ITenantAccessor>(),
            services.GetRequiredService<IReaderCachePartition>(),
            NullLogger<StoreSizeReader>.Instance);
    }
}

public sealed class StoreSizePostgresFixture() : MigratedDatabase("store_size")
{
    public const int LargeRows = 4000;
    public const int SmallRows = 1000;

    public ServiceProvider Provider { get; private set; } = null!;
    public Guid Large { get; private set; }
    public Guid Small { get; private set; }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        Provider = TestContexts.BuildProvider(
            AppConnectionString, configure: services => services.AddScoped<ITenantAccessor, SettableTenantAccessor>());

        Large = await SeedTenantAsync("large", LargeRows);
        Small = await SeedTenantAsync("small", SmallRows);
        // Autovacuum's first pass would otherwise add a visibility map page between a test's reads,
        // and its analyze would overwrite the reltuples a test sets.
        await NpgsqlTestCommands.ExecuteAsync(SuperuserConnectionString, "ALTER TABLE step_counts SET (autovacuum_enabled = false)");
        await NpgsqlTestCommands.ExecuteAsync(SuperuserConnectionString, "VACUUM ANALYZE");
    }

    public override async Task DisposeAsync()
    {
        await Provider.DisposeAsync();
        await base.DisposeAsync();
    }

    private async Task<Guid> SeedTenantAsync(string name, int rows)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(SuperuserConnectionString, tenant, $"size-{name}-{tenant:N}", name);

        var now = DateTime.UtcNow;
        await using var db = await Provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        db.StepCounts.AddRange(Enumerable.Range(0, rows).Select(i =>
            new StepCountEntity { Id = Guid.NewGuid(), Timestamp = now.AddMinutes(-i) }));
        await db.SaveChangesAsync();
        return tenant;
    }

    public async Task<long> RelationBytesAsync(string table)
    {
        await using var conn = new NpgsqlConnection(SuperuserConnectionString);
        await conn.OpenAsync();
        return await conn.ScalarAsync<long>($"SELECT pg_total_relation_size('{table}')");
    }

    public Task<double> ReltuplesAsync(string table) =>
        NpgsqlTestCommands.ScalarAsync<double>(SuperuserConnectionString, $"SELECT reltuples::float8 FROM pg_class WHERE relname = '{table}'");
}
