using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Caching;

public class DataExclusionCacheInvalidationTests
{
    private readonly Mock<ITenantCache> _cache = new();
    private readonly List<string> _cleared = [];

    public DataExclusionCacheInvalidationTests() =>
        _cache.Setup(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string family, CancellationToken _) => _cleared.Add(family))
            .Returns(Task.CompletedTask);

    private DataExclusionCacheInvalidation Invalidation() =>
        new(_cache.Object, NullLogger<DataExclusionCacheInvalidation>.Instance);

    [Fact]
    public async Task An_exclusion_clears_the_statistics_and_the_ehba1c_years_its_time_feeds()
    {
        await Invalidation().WrittenAsync([Exclusion(new(2025, 6, 1), new(2025, 6, 2))]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, $"{TenantCacheFamily.EHbA1c}:2025");
    }

    [Fact]
    public async Task A_span_over_several_years_clears_each_of_them()
    {
        await Invalidation().WrittenAsync([Exclusion(new(2022, 3, 1), new(2025, 6, 1))]);

        _cleared.Should().Contain(Enumerable.Range(2022, 4).Select(y => $"{TenantCacheFamily.EHbA1c}:{y}"));
    }

    [Fact]
    public async Task An_open_exclusion_clears_every_ehba1c_year()
    {
        await Invalidation().WrittenAsync([Exclusion(new(2025, 6, 1), null)]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, TenantCacheFamily.EHbA1c);
    }

    [Fact]
    public async Task A_span_of_another_category_clears_nothing()
    {
        await Invalidation().WrittenAsync([null, new StateSpan { Category = StateSpanCategory.PumpMode, StartTimestamp = new(2025, 6, 1) }]);

        _cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_clear_leaves_the_others_to_run()
    {
        _cache.Setup(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));

        await Invalidation().WrittenAsync([Exclusion(new(2025, 6, 1), new(2025, 6, 2))]);

        _cleared.Should().Contain($"{TenantCacheFamily.EHbA1c}:2025");
    }

    [Fact]
    public async Task The_state_span_service_clears_for_each_exclusion_write_and_reads_the_old_span_only_for_one()
    {
        var repository = new Mock<IStateSpanRepository>();
        var before = Exclusion(new(2024, 6, 1), new(2024, 6, 2));
        var after = Exclusion(new(2025, 6, 1), new(2025, 6, 2));
        var pump = new StateSpan { Id = "p", Category = StateSpanCategory.PumpMode, StartTimestamp = new(2025, 6, 1) };
        repository.Setup(r => r.GetStateSpanByIdAsync("x", It.IsAny<CancellationToken>())).ReturnsAsync(before);
        repository.Setup(r => r.UpdateStateSpanAsync("x", after, It.IsAny<CancellationToken>())).ReturnsAsync(after);
        repository.Setup(r => r.UpdateStateSpanAsync("p", pump, It.IsAny<CancellationToken>())).ReturnsAsync(pump);
        repository.Setup(r => r.DeleteStateSpanAsync("x", It.IsAny<CancellationToken>())).ReturnsAsync([before]);
        repository.Setup(r => r.UpsertStateSpanAsync(after, It.IsAny<CancellationToken>())).ReturnsAsync(after);
        repository.Setup(r => r.RestoreAsync(It.IsAny<Guid>(), WriteOrigin.Live, It.IsAny<CancellationToken>())).ReturnsAsync(after);
        var service = new StateSpanService(repository.Object, NullLogger<StateSpanService>.Instance, Invalidation());

        await service.UpdateStateSpanAsync("p", pump);
        repository.Verify(r => r.GetStateSpanByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _cleared.Should().BeEmpty();

        await service.UpdateStateSpanAsync("x", after);
        _cleared.Should().Contain([$"{TenantCacheFamily.EHbA1c}:2024", $"{TenantCacheFamily.EHbA1c}:2025"], "a move clears the year it leaves");

        foreach (var write in new Func<Task>[]
                 {
                     () => service.UpsertStateSpanAsync(after),
                     () => service.DeleteStateSpanAsync("x"),
                     () => service.RestoreStateSpanAsync(Guid.CreateVersion7()),
                 })
        {
            _cleared.Clear();
            await write();
            _cleared.Should().Contain(TenantCacheFamily.Statistics);
        }
    }

    private static StateSpan Exclusion(DateTime start, DateTime? end) => new()
    {
        Id = "x",
        Category = StateSpanCategory.DataExclusion,
        State = nameof(DataExclusionState.UserMarked),
        StartTimestamp = DateTime.SpecifyKind(start, DateTimeKind.Utc),
        EndTimestamp = end is { } e ? DateTime.SpecifyKind(e, DateTimeKind.Utc) : null,
    };
}
