using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="DndWindowRepository"/> over an InMemory store: that the active read agrees with
/// <see cref="DndWindowSnapshot.IsActiveAt"/>, the manual toggle's supersede rule, and that a write is
/// announced after its save only when it changed a window.
/// </summary>
[Trait("Category", "Unit")]
public class DndWindowModuleTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 9, 0, 0, TimeSpan.Zero);

    private readonly DbContextOptions<NocturneDbContext> _options = new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase($"dnd_window_repo_{Guid.NewGuid()}")
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options;

    private readonly FakeTimeProvider _clock = new(Now);

    private NocturneDbContext Db() => new(_options) { TenantId = Tenant };

    private TestNocturneDbContextFactory Factory() => new(Db());

    private DateTime At(double hours) => Now.UtcDateTime.AddHours(hours);

    private static DndWindowEntity Window(
        DndScope scope, DateTime startedAt, DateTime? endsAt = null, DateTime? clearedAt = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Tenant,
        Scope = scope,
        StartedAt = startedAt,
        EndsAt = endsAt,
        ClearedAt = clearedAt,
        CreatedAt = startedAt,
    };

    /// <summary>
    /// The read is the snapshot's rule applied to every stored row, whatever the query filters
    /// on. A window that has started at this instant is active, one that ends at it is not.
    /// </summary>
    [Fact]
    public async Task GetActiveReturnsExactlyTheWindowsTheSnapshotRuleAccepts()
    {
        var rows = new[]
        {
            Window(DndScope.All, At(-2)),
            Window(DndScope.Lows, At(-2), endsAt: At(1)),
            Window(DndScope.Highs, At(0)),
            Window(DndScope.Highs, At(-2), endsAt: At(0)),
            Window(DndScope.Lows, At(-2), endsAt: At(-1)),
            Window(DndScope.All, At(-2), clearedAt: At(-1)),
            Window(DndScope.Lows, At(1), endsAt: At(2)),
            Window(DndScope.All, At(-3), clearedAt: At(0)),
        };
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(rows);
            await seed.SaveChangesAsync();
        }

        var active = await new DndWindowRepository(Factory(), _clock).GetActiveAsync(scope: null, default);

        var expected = rows
            .Where(w => new DndWindowSnapshot(w.Scope, w.StartedAt, w.EndsAt, w.ClearedAt, w.CreatedAt).IsActiveAt(Now.UtcDateTime))
            .Select(w => w.Id);
        active.Select(w => w.Id).Should().BeEquivalentTo(expected);
        active.Should().HaveCount(3, "the fixture holds three windows in force at the instant");
    }

    [Fact]
    public async Task GetActiveReturnsEarliestStartedFirstAndCanNarrowToAScope()
    {
        var later = Window(DndScope.All, At(-1));
        var earlier = Window(DndScope.All, At(-3));
        var lows = Window(DndScope.Lows, At(-2));
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(later, earlier, lows);
            await seed.SaveChangesAsync();
        }
        var repo = new DndWindowRepository(Factory(), _clock);

        (await repo.GetActiveAsync(scope: null, default)).Select(w => w.Id)
            .Should().Equal(earlier.Id, lows.Id, later.Id);
        (await repo.GetActiveAsync(DndScope.All, default)).Select(w => w.Id)
            .Should().Equal(earlier.Id, later.Id);
    }

    [Fact]
    public async Task EnsureManualKeepsTheEarliestActiveWindowAndSupersedesTheRest()
    {
        var keep = Window(DndScope.All, At(-3));
        var extra = Window(DndScope.All, At(-1));
        var pending = Window(DndScope.All, At(4), endsAt: At(6));
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(keep, extra, pending);
            await seed.SaveChangesAsync();
        }

        await new DndWindowRepository(Factory(), _clock).EnsureManualAsync(At(2), default);

        await using var db = Db();
        var kept = await db.DndWindows.SingleAsync(w => w.Id == keep.Id);
        kept.EndsAt.Should().Be(At(2));
        kept.StartedAt.Should().Be(At(-3));
        kept.ClearedAt.Should().BeNull();

        var superseded = await db.DndWindows.SingleAsync(w => w.Id == extra.Id);
        superseded.ClearedAt.Should().Be(Now.UtcDateTime);
        superseded.ClearedBy.Should().Be(DndWindowRepository.SupersededBy);

        var untouched = await db.DndWindows.SingleAsync(w => w.Id == pending.Id);
        untouched.ClearedAt.Should().BeNull("a window not yet started is not active, so the toggle leaves it");
    }

    [Fact]
    public async Task TheOverlapReadsExcludeAWindowThatOnlyTouchesTheRangeEdges()
    {
        var rows = new[]
        {
            Window(DndScope.All, At(0), endsAt: At(1)),
            Window(DndScope.All, At(-2), endsAt: At(0)),
            Window(DndScope.All, At(1), endsAt: At(2)),
            Window(DndScope.All, At(-2), clearedAt: At(0)),
            Window(DndScope.All, At(-2), clearedAt: At(0.5)),
            Window(DndScope.All, At(-2)),
        };
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(rows);
            await seed.SaveChangesAsync();
        }
        var repository = new DndWindowRepository(Factory(), _clock);

        var read = await repository.GetOverlappingAsync(At(0), At(1), 100, default);

        read.Select(w => w.Id).Should().BeEquivalentTo(new[] { rows[0].Id, rows[4].Id, rows[5].Id });
        (await repository.AnyOverlappingAsync(At(0), At(1), default)).Should().BeTrue();
        (await repository.AnyOverlappingAsync(At(1), At(2), default)).Should().BeTrue();
        (await repository.AnyOverlappingAsync(At(-3), At(-2), default)).Should().BeFalse();
    }

    [Fact]
    public async Task AWindowClearedExactlyAtTheStartOfTheRangeIsNotRead()
    {
        await using (var seed = Db())
        {
            seed.DndWindows.Add(Window(DndScope.All, At(-2), clearedAt: At(0)));
            await seed.SaveChangesAsync();
        }
        var repository = new DndWindowRepository(Factory(), _clock);

        (await repository.GetOverlappingAsync(At(0), At(1), 100, default)).Should().BeEmpty();
        (await repository.AnyOverlappingAsync(At(0), At(1), default)).Should().BeFalse();
        (await repository.AnyOverlappingAsync(At(-0.5), At(1), default)).Should().BeTrue();
    }

    [Fact]
    public async Task CreateLeavesAWindowThatOnlyTouchesTheNewOnesEdges()
    {
        var endsAtStart = Window(DndScope.All, At(-2), endsAt: At(0));
        var startsAtEnd = Window(DndScope.All, At(1), endsAt: At(2));
        var overlapping = Window(DndScope.All, At(-1), endsAt: At(0.5));
        var otherScope = Window(DndScope.Lows, At(-1), endsAt: At(0.5));
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(endsAtStart, startsAtEnd, overlapping, otherScope);
            await seed.SaveChangesAsync();
        }

        await new DndWindowRepository(Factory(), _clock).CreateAsync(
            new NewDndWindow(Guid.CreateVersion7(), DndScope.All, At(0), At(1), "test"), default);

        await using var db = Db();
        var windows = await db.DndWindows.ToDictionaryAsync(w => w.Id);
        windows[endsAtStart.Id].EndsAt.Should().Be(At(0));
        windows[endsAtStart.Id].ClearedAt.Should().BeNull();
        windows[startsAtEnd.Id].ClearedAt.Should().BeNull();
        windows[startsAtEnd.Id].StartedAt.Should().Be(At(1));
        windows[overlapping.Id].EndsAt.Should().Be(At(0));
        windows[otherScope.Id].EndsAt.Should().Be(At(0.5));
    }

    /// <summary>Another request stores <paramref name="stored"/> just before this one's save, which PostgreSQL then refuses.</summary>
    private sealed class RefusedSave(DndWindowRepository other, NewDndWindow stored, string sqlState) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await other.CreateAsync(stored, cancellationToken);
            throw new DbUpdateException("refused", new PostgresException("refused", "ERROR", "ERROR", sqlState));
        }
    }

    private Task<DndWindowCreateResult> CreateWhileAnotherIsStoredAsync(NewDndWindow window, NewDndWindow stored, string sqlState)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>(_options)
            .AddInterceptors(new RefusedSave(new DndWindowRepository(Factory(), _clock), stored, sqlState)).Options;
        var contexts = new SuppliedContextFactory(() => new NocturneDbContext(options) { TenantId = Tenant });
        return new DndWindowRepository(contexts, _clock).CreateAsync(window, default);
    }

    private NewDndWindow AllFromNow(string source) => new(Guid.CreateVersion7(), DndScope.All, At(0), At(1), source);

    [Fact]
    public async Task AWindowSentTwiceAtOnceIsAnsweredWithTheStoredOne()
    {
        var window = AllFromNow("app");

        var second = await CreateWhileAnotherIsStoredAsync(window, window, PostgresErrorCodes.UniqueViolation);

        second.Outcome.Should().Be(DndWindowCreateOutcome.Existing);
        (second.Window!.Id, second.Window.Source).Should().Be((window.Id, "app"));
    }

    [Fact]
    public async Task AWindowWhoseIdAnotherTenantHasIsNotAnsweredWithAnotherWindow()
    {
        var refused = await CreateWhileAnotherIsStoredAsync(AllFromNow("app"), AllFromNow("web"), PostgresErrorCodes.UniqueViolation);

        refused.Should().Be(new DndWindowCreateResult(DndWindowCreateOutcome.IdInUse, null));
    }

    [Fact]
    public async Task AWindowTheDatabaseRefusesForLackOfRightsFails()
    {
        var create = () => CreateWhileAnotherIsStoredAsync(
            AllFromNow("app"), AllFromNow("web"), PostgresErrorCodes.InsufficientPrivilege);

        await create.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task ClearEndsOnlyTheWindowAsked()
    {
        var windows = new[] { Window(DndScope.Highs, At(-3)), Window(DndScope.Lows, At(-2)), Window(DndScope.All, At(-1)) };
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(windows);
            await seed.SaveChangesAsync();
        }

        var cleared = await new DndWindowRepository(Factory(), _clock).ClearAsync(windows[1].Id, default);

        cleared!.Id.Should().Be(windows[1].Id);
        await using var db = Db();
        (await db.DndWindows.Where(w => w.ClearedAt != null).Select(w => w.Id).ToListAsync()).Should().Equal(windows[1].Id);
    }

    [Fact]
    public async Task ClearManualEndsTheMuteOfEveryAlertAndLeavesAMuteOfLowsOrHighs()
    {
        var all = Window(DndScope.All, At(-1));
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(
                Window(DndScope.Lows, At(-2)), all, Window(DndScope.Highs, At(1), endsAt: At(2)));
            await seed.SaveChangesAsync();
        }

        await new DndWindowRepository(Factory(), _clock).ClearManualAsync(default);

        await using var db = Db();
        (await db.DndWindows.Where(w => w.ClearedAt != null).Select(w => w.Id).ToListAsync()).Should().Equal(all.Id);
    }

    /// <summary>A window cleared earlier keeps the time it was cleared, so a replay shows the mute only while it was on.</summary>
    [Fact]
    public async Task CreateLeavesAWindowAlreadyClearedAsItWas()
    {
        var running = Window(DndScope.All, At(-2), clearedAt: At(-1));
        var scheduled = Window(DndScope.All, At(0.5), clearedAt: At(-1));
        await using (var seed = Db())
        {
            seed.DndWindows.AddRange(running, scheduled);
            await seed.SaveChangesAsync();
        }

        await new DndWindowRepository(Factory(), _clock).CreateAsync(
            new NewDndWindow(Guid.CreateVersion7(), DndScope.All, At(0), At(1), "test"), default);

        await using var db = Db();
        var windows = await db.DndWindows.ToDictionaryAsync(w => w.Id);
        foreach (var cleared in new[] { running, scheduled })
            (windows[cleared.Id].ClearedAt, windows[cleared.Id].ClearedBy, windows[cleared.Id].EndsAt)
                .Should().Be(((DateTime?)At(-1), (string?)null, (DateTime?)null));
    }

    [Fact]
    public async Task EnsureManualStoresAWebWindowStartingNowWhenNoneIsActive()
    {
        await new DndWindowRepository(Factory(), _clock).EnsureManualAsync(At(1), default);

        await using var db = Db();
        var window = await db.DndWindows.SingleAsync();
        window.Scope.Should().Be(DndScope.All);
        window.StartedAt.Should().Be(Now.UtcDateTime);
        window.EndsAt.Should().Be(At(1));
        window.Source.Should().Be("web");
    }

    [Fact]
    public async Task EachWriteThatChangesAWindowIsAnnouncedAfterItsSave()
    {
        var changes = new ReadAtPublishRecordChanges<int>(async () =>
        {
            await using var db = Db();
            return await db.DndWindows.CountAsync(w => w.ClearedAt == null);
        });
        var repository = new DndWindowRepository(Factory(), _clock, changes);
        var id = Guid.CreateVersion7();

        await repository.CreateAsync(new NewDndWindow(id, DndScope.All, At(0), At(1), "test"), default);
        await repository.ClearAsync(id, default);
        await repository.EnsureManualAsync(At(1), default);
        await repository.ClearManualAsync(default);

        changes.ReadsAtEachPublishOf(typeof(DndWindowRecord)).Should().Equal(1, 0, 1, 0);
    }

    [Fact]
    public async Task AWriteThatChangesNoWindowIsNotAnnounced()
    {
        var changes = new RecordingRecordChanges();
        var repository = new DndWindowRepository(Factory(), _clock, changes);
        var window = new NewDndWindow(Guid.CreateVersion7(), DndScope.All, At(0), At(1), "test");
        await repository.CreateAsync(window, default);
        await repository.ClearAsync(window.Id, default);
        changes.Clear();

        (await repository.CreateAsync(window, default)).Outcome.Should().Be(DndWindowCreateOutcome.Existing);
        await repository.ClearAsync(window.Id, default);
        await repository.ClearAsync(Guid.CreateVersion7(), default);
        await repository.ClearManualAsync(default);

        changes.Batches.Should().BeEmpty();
    }
}
