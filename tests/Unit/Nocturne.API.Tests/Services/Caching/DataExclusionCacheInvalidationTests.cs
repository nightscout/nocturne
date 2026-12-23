using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories.V4;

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
        new(_cache.Object);

    private Task ClearAsync(StateSpan[]? created = null, StateSpan[]? updated = null, StateSpan[]? deleted = null) =>
        Invalidation().ClearForAsync(created ?? [], updated ?? [], deleted ?? []);

    [Fact]
    public async Task A_created_exclusion_clears_the_statistics_and_the_ehba1c_years_its_time_feeds()
    {
        await ClearAsync(created: [Exclusion(new(2025, 6, 1), new(2025, 6, 2))]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, $"{TenantCacheFamily.EHbA1c}:2025");
    }

    [Fact]
    public async Task A_span_over_several_years_clears_each_of_them()
    {
        await ClearAsync(created: [Exclusion(new(2022, 3, 1), new(2025, 6, 1))]);

        _cleared.Should().Contain(Enumerable.Range(2022, 4).Select(y => $"{TenantCacheFamily.EHbA1c}:{y}"));
    }

    [Fact]
    public async Task An_open_exclusion_clears_every_ehba1c_year()
    {
        await ClearAsync(created: [Exclusion(new(2025, 6, 1), null)]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, TenantCacheFamily.EHbA1c);
    }

    [Fact]
    public async Task One_open_exclusion_among_closed_ones_clears_every_ehba1c_year()
    {
        await ClearAsync(created: [Exclusion(new(2025, 6, 1), new(2025, 6, 2)), Exclusion(new(2025, 7, 1), null)]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, TenantCacheFamily.EHbA1c);
    }

    [Fact]
    public async Task An_updated_exclusion_clears_every_ehba1c_year_because_its_old_range_is_not_known()
    {
        await ClearAsync(updated: [Exclusion(new(2025, 6, 1), new(2025, 6, 2))]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, TenantCacheFamily.EHbA1c);
    }

    [Fact]
    public async Task An_updated_exclusion_clears_every_ehba1c_year_though_a_created_one_names_a_single_year()
    {
        await ClearAsync(
            created: [Exclusion(new(2025, 6, 1), new(2025, 6, 2))],
            updated: [Exclusion(new(2025, 7, 1), new(2025, 7, 2))]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, TenantCacheFamily.EHbA1c);
    }

    [Fact]
    public async Task A_deleted_exclusion_clears_the_years_of_its_own_range()
    {
        await ClearAsync(deleted: [Exclusion(new(2024, 6, 1), new(2024, 6, 2))]);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, $"{TenantCacheFamily.EHbA1c}:2024");
    }

    [Fact]
    public async Task A_span_of_another_category_clears_nothing()
    {
        var pump = new StateSpan { Category = StateSpanCategory.PumpMode, StartTimestamp = new(2025, 6, 1) };

        await ClearAsync(created: [pump], updated: [pump], deleted: [pump]);

        _cleared.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task A_state_span_change_of_any_origin_clears_before_any_announcement(WriteOrigin origin)
    {
        var order = new List<string>();
        var announce = new Mock<IRecordChangeSubscriber>();
        announce.SetupGet(s => s.Stage).Returns(RecordChangeStage.Announce);
        announce.Setup(s => s.OnChangedAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add($"announce after {_cleared.Count} cleared"))
            .Returns(Task.CompletedTask);
        var publisher = new RecordChangePublisher(
            [announce.Object, new DataExclusionRecordChangeSubscriber(Invalidation())]);

        await publisher.PublishAsync(
            RecordsChanged.Of<StateSpan>(origin, created: [Exclusion(new(2025, 6, 1), new(2025, 6, 2))]),
            CancellationToken.None);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, $"{TenantCacheFamily.EHbA1c}:2025");
        order.Should().Equal("announce after 2 cleared");
    }

    [Fact]
    public async Task A_category_move_out_of_the_exclusions_clears_the_years_of_the_old_form_in_the_deleted()
    {
        var subscriber = new DataExclusionRecordChangeSubscriber(Invalidation());
        var moved = new StateSpan { Id = "x", Category = StateSpanCategory.Exercise, StartTimestamp = new(2024, 6, 1) };

        await subscriber.OnChangedAsync(
            RecordsChanged.Of<StateSpan>(
                WriteOrigin.Live, updated: [moved], deleted: [Exclusion(new(2024, 6, 1), new(2024, 6, 2))]),
            CancellationToken.None);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, $"{TenantCacheFamily.EHbA1c}:2024");
    }

    [Fact]
    public void The_domain_services_register_the_subscriber_beside_the_other_record_change_subscribers()
    {
        var services = new ServiceCollection().AddDomainServices();

        services.Should().Contain(d =>
            d.ServiceType == typeof(IRecordChangeSubscriber)
            && d.ImplementationType == typeof(DataExclusionRecordChangeSubscriber)
            && d.Lifetime == ServiceLifetime.Scoped);
    }

    [Fact]
    public async Task A_change_of_another_record_type_clears_nothing()
    {
        var subscriber = new DataExclusionRecordChangeSubscriber(Invalidation());

        await subscriber.OnChangedAsync(
            new RecordsChanged([new RecordTypeChange(
                typeof(Entry), WriteOrigin.Live, [Exclusion(new(2025, 6, 1), null)], [], [])]),
            CancellationToken.None);

        _cleared.Should().BeEmpty();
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
