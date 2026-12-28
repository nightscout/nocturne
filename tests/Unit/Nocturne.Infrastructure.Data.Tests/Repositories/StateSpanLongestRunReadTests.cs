using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>Which windows a span with no end is read into, by the <see cref="StateSpanLongestRun"/> of its category.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class StateSpanLongestRunReadTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = Now.AddDays(-7);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.NewGuid(), "test");
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;

    public StateSpanLongestRunReadTests()
    {
        _context = _db.CreateContext();
        _context.Clock = new FakeTimeProvider(Now);
        _spans = new StateSpanRepository(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private async Task SeedAsync(StateSpanCategory category, params (DateTime Start, DateTime? End)[] spans)
    {
        _context.StateSpans.AddRange(spans.Select(s => new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = category.ToString(),
            State = "Active",
            Source = "a",
            StartTimestamp = s.Start,
            EndTimestamp = s.End,
        }));
        await _context.SaveChangesAsync();
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise, 24, 1)]
    [InlineData(StateSpanCategory.Exercise, 25, 0)]
    [InlineData(StateSpanCategory.PumpConnectivity, 24, 1)]
    [InlineData(StateSpanCategory.PumpConnectivity, 25, 0)]
    [InlineData(StateSpanCategory.Illness, 500, 1)]
    [InlineData(StateSpanCategory.Travel, 500, 1)]
    [InlineData(StateSpanCategory.Override, 500, 1)]
    public async Task ASpanWithNoEnd_IsReadIntoAWindowItsLongestRunReaches(
        StateSpanCategory category, int startedHoursBefore, int expected)
    {
        await SeedAsync(category, (From.AddHours(-startedHoursBefore), null));

        (await _spans.GetByCategories([category], From, Now))[category].Should().HaveCount(expected);
        (await _spans.GetByCategory(category, From, Now)).Should().HaveCount(expected);
        (await _spans.GetStateSpansAsync(category, from: From, to: Now)).Should().HaveCount(expected);
        (await _spans.CountStateSpansAsync(category, from: From, to: Now)).Should().Be(expected);
        (await _spans.GetStateSpansAsync(category)).Should().ContainSingle("a read with no window lists it, so a person can end it");
    }

    [Fact]
    public async Task AnExerciseWithAStoredEnd_IsReadHoweverLongItRan()
    {
        await SeedAsync(StateSpanCategory.Exercise, (From.AddHours(-72), From.AddHours(1)));

        (await _spans.GetByCategories([StateSpanCategory.Exercise], From, Now))[StateSpanCategory.Exercise].Should().ContainSingle();
        (await _spans.GetStateSpansAsync(StateSpanCategory.Exercise, from: From, to: Now)).Should().ContainSingle();
    }

    [Fact]
    public async Task AWindowFromTheFirstInstant_IsRead()
    {
        await SeedAsync(StateSpanCategory.Exercise, (From, null));

        (await _spans.GetStateSpansAsync(StateSpanCategory.Exercise, from: DateTime.MinValue)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise, 24, true)]
    [InlineData(StateSpanCategory.Exercise, 25, false)]
    [InlineData(StateSpanCategory.Illness, 500, true)]
    public async Task EverySpan_IsEitherActiveOrNot(StateSpanCategory category, int startedHoursAgo, bool running)
    {
        var open = Now.AddHours(-startedHoursAgo);
        await SeedAsync(category, (open, null), (Now.AddHours(-600), Now.AddHours(-599)));

        var active = await _spans.GetStateSpansAsync(category, active: true);
        var inactive = await _spans.GetStateSpansAsync(category, active: false);

        active.Select(s => s.StartTimestamp).Should().Equal(running ? [open] : []);
        inactive.Select(s => s.StartTimestamp).Should().Equal(running ? [Now.AddHours(-600)] : [open, Now.AddHours(-600)]);
    }
}
