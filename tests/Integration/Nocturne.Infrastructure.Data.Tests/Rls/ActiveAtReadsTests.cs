using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The point-in-time reads, on PostgreSQL: whether a span that ends exactly at the instant is active at it.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ActiveAtReadsTests : IAsyncLifetime
{
    private static readonly DateTime Instant = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly RlsCompletenessFixture _fx;
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public ActiveAtReadsTests(RlsCompletenessFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(_fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task A_state_span_ending_exactly_at_the_instant_is_not_active_at_it()
    {
        await SeedAsync(db => db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = "PumpMode",
            State = "Automatic",
            Source = "a",
            StartTimestamp = Instant.AddHours(-1),
            EndTimestamp = Instant,
        }));

        (await WithScopeAsync(s => StateSpans(s).GetActiveAtAsync(StateSpanCategory.PumpMode, null, Instant))).Should().BeNull();
        (await WithScopeAsync(s => StateSpans(s).GetActiveAtAsync(StateSpanCategory.PumpMode, null, Instant.AddMilliseconds(-1)))).Should().NotBeNull();
    }

    [Fact]
    public async Task A_temporary_target_is_active_until_its_cancel()
    {
        await SeedAsync(db => db.StateSpans.AddRange(
            new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "TemporaryTarget",
                State = "Active",
                Source = "a",
                StartTimestamp = Instant.AddMinutes(-30),
                EndTimestamp = Instant.AddMinutes(30),
            },
            new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "TemporaryTarget",
                State = "Cancelled",
                Source = "b",
                StartTimestamp = Instant,
            }));

        (await WithScopeAsync(s => StateSpans(s).GetActiveAtAsync(StateSpanCategory.TemporaryTarget, null, Instant))).Should().BeNull();
        (await WithScopeAsync(s => StateSpans(s).GetActiveAtAsync(StateSpanCategory.TemporaryTarget, "Cancelled", Instant))).Should().BeNull();
        (await WithScopeAsync(s => StateSpans(s).GetActiveAtAsync(StateSpanCategory.TemporaryTarget, null, Instant.AddMilliseconds(-1))))
            .Should().NotBeNull().And.Match<StateSpan>(t => t.State == "Active");
    }

    [Theory]
    [InlineData("Illness")]
    [InlineData("Override")]
    public async Task A_state_a_person_ends_is_still_active_after_three_weeks(string category)
    {
        await SeedAsync(db => db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = category,
            State = "Custom",
            Source = "a",
            StartTimestamp = Instant.AddDays(-21),
        }));

        (await WithScopeAsync(s => StateSpans(s).GetActiveAtAsync(Enum.Parse<StateSpanCategory>(category), null, Instant)))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task An_open_exercise_is_active_for_its_longest_run_and_unknown_until_a_later_start()
    {
        var start = Instant - StateSpanLongestRun.Duration;
        await SeedAsync(db => db.StateSpans.AddRange(
            new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "Exercise",
                State = "Running",
                Source = "a",
                StartTimestamp = start,
            },
            new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "Exercise",
                State = "Walking",
                Source = "b",
                StartTimestamp = Instant.AddHours(1),
                EndTimestamp = Instant.AddHours(2),
            }));

        async Task<(bool Active, bool Unknown)> ReadAsync(DateTime at) =>
            (await WithScopeAsync(s => StateSpans(s).GetActiveAtAsync(StateSpanCategory.Exercise, null, at)) is not null,
                await WithScopeAsync(s => StateSpans(s).IsOverrunAtAsync(StateSpanCategory.Exercise, null, at)));

        (await ReadAsync(Instant)).Should().Be((true, false));
        (await ReadAsync(Instant.AddMilliseconds(1))).Should().Be((false, true));
        (await ReadAsync(Instant.AddHours(1))).Should().Be((true, false));
        (await ReadAsync(Instant.AddHours(2))).Should().Be((false, false));
    }

    [Fact]
    public async Task An_exercise_with_no_end_is_listed_active_until_its_longest_run_is_past()
    {
        var now = DateTime.UtcNow;
        var (running, overrun) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await SeedAsync(db => db.StateSpans.AddRange(
            new StateSpanEntity { Id = running, Category = "Exercise", State = "Running", Source = "a", StartTimestamp = now.AddHours(-1) },
            new StateSpanEntity { Id = overrun, Category = "Exercise", State = "Running", Source = "a", StartTimestamp = now.AddHours(-30) }));

        Task<Guid?[]> ListAsync(bool? active, DateTime? from = null) => WithScopeAsync(async s =>
            (await StateSpans(s).GetStateSpansAsync(StateSpanCategory.Exercise, from: from, active: active)).Select(x => x.RecordId).ToArray());

        (await ListAsync(active: true)).Should().Equal(running);
        (await ListAsync(active: false)).Should().Equal(overrun);
        (await ListAsync(active: null, from: now.AddHours(-5))).Should().Equal(running);
        (await ListAsync(active: null, from: now.AddHours(-7))).Should().Equal(running, overrun);
    }

    [Fact]
    public async Task An_alert_excursion_ending_exactly_at_the_instant_was_open_at_it()
    {
        var rule = new AlertRuleEntity { Id = Guid.CreateVersion7(), Name = "Low" };
        await SeedAsync(db =>
        {
            db.AlertRules.Add(rule);
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = Guid.CreateVersion7(),
                AlertRuleId = rule.Id,
                StartedAt = Instant.AddHours(-1),
                EndedAt = Instant,
            });
        });

        (await WithScopeAsync(s => Alerts(s).HadExcursionOpenAtAsync(rule.Id, Instant, CancellationToken.None))).Should().BeTrue();
        (await WithScopeAsync(s => Alerts(s).HadExcursionOpenAtAsync(rule.Id, Instant.AddMilliseconds(1), CancellationToken.None))).Should().BeFalse();
    }

    private async Task SeedAsync(Action<NocturneDbContext> add)
    {
        await using var db = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        add(db);
        await db.SaveChangesAsync();
    }

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> read)
    {
        await using var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        return await read(scope.ServiceProvider);
    }

    private static StateSpanRepository StateSpans(IServiceProvider scope) => new(
        scope.GetRequiredService<INocturneDbContextFactory>(),
        new Mock<IDuplicateLinker>().Object,
        new TestAuditActor(),
        NullLogger<StateSpanRepository>.Instance);

    private static AlertRepository Alerts(IServiceProvider scope) => new(scope.GetRequiredService<INocturneDbContextFactory>());
}
