using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class StateSpanRepositoryTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-000000000099");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Mock<IDuplicateLinker> _mockDedup;
    private readonly StateSpanRepository _repository;
    private readonly Mock<ILogger<StateSpanRepository>> _logger = new();
    private readonly SaveCounter _saves = new();
    private readonly StatementCounter _statements = new();

    /// <summary>
    /// The one audit context both the repository and the interceptor read, so flipping
    /// <see cref="TestAuditActor.IsSystem"/> switches a delete between user-initiated and
    /// system sweep the way <c>SystemAuditScope</c> does in the connector pipeline.
    /// </summary>
    private readonly TestAuditActor _auditContext = new()
    {
        SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
        SubjectName = "tester",
        AuthType = "SessionCookie",
    };

    public StateSpanRepositoryTests()
    {
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.Setup(x => x.HttpContext).Returns((HttpContext)null!);

        _db = TestDbContextFactory.CreateSqliteWithTenant(
                TestTenantId, "test", new MutationAuditInterceptor(), _saves, _statements)
            .SeedTenant(OtherTenantId, "other");

        _context = _db.CreateContext();
        _context.AttributedTo(_auditContext);
        _mockDedup = new Mock<IDuplicateLinker>();
        _logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        _repository = new StateSpanRepository(
            _context.AsFactory(), _mockDedup.Object, _auditContext, _logger.Object);
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class StatementCounter : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public int Selects { get; private set; }

        public int Updates { get; private set; }

        public int Transactions { get; private set; }

        public void Reset() => (Selects, Updates, Transactions) = (0, 0, 0);

        public ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<System.Data.Common.DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Transactions++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Selects++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
                Updates++;
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AcceptWrittenEnds_SettlesBothStampsOfATrackedSpanAsStored()
    {
        var start = DateTime.UtcNow.AddHours(-3);
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Category = "Override",
            State = "Custom",
            StartTimestamp = start,
        };
        _context.StateSpans.Add(span);
        await _context.SaveChangesAsync();
        var stored = DateTime.UtcNow.AddHours(1);

        _context.AcceptWrittenEnds(
            new Dictionary<Guid, StateSpanSupersessionExtensions.WrittenEnd>
            {
                [span.Id] = new(start.AddHours(1), null, false, stored),
            },
            [span]);

        span.UpdatedAt.Should().Be(stored);
        span.SysUpdatedAt.Should().Be(stored);
        span.EndTimestamp.Should().Be(start.AddHours(1));
        _context.Entry(span).State.Should().Be(Microsoft.EntityFrameworkCore.EntityState.Unchanged);
    }

    [Fact]
    public async Task UpsertStateSpanAsync_NewOverride_SupersedesExistingOpenOverride()
    {
        // Arrange - insert an open override span
        var existingSpan = new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "nightscout",
            OriginalId = "old-override"
        };
        await _repository.UpsertStateSpanAsync(existingSpan, WriteOrigin.Live);

        // Act - insert a new override span
        var newSpan = new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "nightscout",
            OriginalId = "new-override"
        };
        var result = await _repository.UpsertStateSpanAsync(newSpan, WriteOrigin.Live);

        // Assert - the old span should now be closed and superseded
        var allSpans = (await _repository.GetStateSpansAsync(
            category: StateSpanCategory.Override)).ToList();

        var oldSpan = allSpans.First(s => s.OriginalId == "old-override");
        oldSpan.EndTimestamp.Should().Be(new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc));
        oldSpan.SupersededById.Should().NotBeNullOrEmpty();
        oldSpan.IsActive.Should().BeFalse();

        var newSpanResult = allSpans.First(s => s.OriginalId == "new-override");
        newSpanResult.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_OlderStartingSpan_DoesNotSupersedeALaterOpenSpan()
    {
        // Historical backfill can insert a span that starts BEFORE an already-open one (a pump that
        // reports newest-first, ingested out of order). Superseding the later span would close it at
        // the earlier span's start — inverting it (end < start) and clearing a live suspension.
        var laterStart = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);
        var laterOpen = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = laterStart,
            EndTimestamp = null,
            Source = "Trio",
            OriginalId = "pump-suspended:later",
        };
        await _repository.UpsertStateSpanAsync(laterOpen, WriteOrigin.Live);

        // A backfilled suspension that STARTS EARLIER arrives afterwards.
        var earlier = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2026, 1, 1, 10, 30, 0, DateTimeKind.Utc),
            Source = "Trio",
            OriginalId = "pump-suspended:earlier",
        };
        await _repository.UpsertStateSpanAsync(earlier, WriteOrigin.Live);

        var spans = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).ToList();

        var later = spans.First(s => s.OriginalId == "pump-suspended:later");
        later.EndTimestamp.Should().BeNull("a span that starts after the inserted one must not be superseded");
        later.SupersededById.Should().BeNullOrEmpty();
        later.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_PumpModeAutomatic_DoesNotSupersedeOpenSuspended()
    {
        // Suspended (LGS) and Automatic/Manual loop mode are independent dimensions that can overlap,
        // so opening one must NOT close the other even though both share the PumpMode category.
        var suspended = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "CareLink NGP",
            OriginalId = "suspend-1",
        };
        await _repository.UpsertStateSpanAsync(suspended, WriteOrigin.Live);

        var automatic = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Automatic.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 5, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "CareLink NGP",
            OriginalId = "auto-1",
        };
        await _repository.UpsertStateSpanAsync(automatic, WriteOrigin.Live);

        var spans = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).ToList();
        spans.First(s => s.OriginalId == "suspend-1").IsActive
            .Should().BeTrue("a different-state PumpMode span must not close the suspension span");
        spans.First(s => s.OriginalId == "auto-1").IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_PumpModeSameState_SupersedesOpenSpan()
    {
        // A newer open span of the same PumpMode state, on its line, closes the prior.
        var first = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Automatic.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "CareLink NGP",
            OriginalId = "auto-old",
        };
        await _repository.UpsertStateSpanAsync(first, WriteOrigin.Live);

        var second = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Automatic.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "CareLink NGP",
            OriginalId = "auto-new",
        };
        await _repository.UpsertStateSpanAsync(second, WriteOrigin.Live);

        var spans = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).ToList();
        spans.First(s => s.OriginalId == "auto-old").IsActive
            .Should().BeFalse("a newer same-state span supersedes the prior open one");
        spans.First(s => s.OriginalId == "auto-new").IsActive.Should().BeTrue();
    }

    /// <summary>
    /// Automatic and Manual are on one line, so a later Manual span ends an open Automatic one at its start,
    /// whichever arrives first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertStateSpanAsync_PumpModeManual_EndsAnOpenAutomaticSpanAtItsStart(bool manualFirst)
    {
        var automatic = Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Automatic), 10, "auto");
        var manual = Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Manual), 11, "manual");
        foreach (var span in manualFirst ? new[] { manual, automatic } : [automatic, manual])
            await _repository.UpsertStateSpanAsync(span, WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["auto"].EndTimestamp.Should().Be(BatchDay.AddHours(11));
        rows["auto"].SupersededById.Should().Be(rows["manual"].Id);
        rows["manual"].EndTimestamp.Should().BeNull();
    }

    /// <summary>A suspension is on a line of its own, so a later one leaves an open loop mode open.</summary>
    [Fact]
    public async Task UpsertStateSpanAsync_PumpModeSuspended_DoesNotEndAnOpenAutomaticSpan()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Automatic), 10, "auto"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), 11, "suspended"), WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["auto"].EndTimestamp.Should().BeNull();
        rows["auto"].SupersededById.Should().BeNull();
    }

    /// <summary>
    /// A Manual span dated ahead ends an open Automatic span at its start. Once it ends at its own start it
    /// ends nothing, so the store reopens Automatic.
    /// </summary>
    [Fact]
    public async Task UpdateStateSpansAsync_AManualSpanEndedAtItsOwnStart_ReopensTheAutomaticSpanItEnded()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Automatic), 10, "auto"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Manual), 40, "manual-ahead"), WriteOrigin.Live);
        (await LiveRowsAsync())["auto"].EndTimestamp.Should().Be(BatchDay.AddHours(40));

        var ahead = Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Manual), 40, "manual-ahead", endHour: 40);
        ahead.Id = (await LiveRowsAsync())["manual-ahead"].Id.ToString();
        (await _repository.UpdateStateSpansAsync([ahead], WriteOrigin.Live)).Should().NotContainNulls();

        var reopened = (await LiveRowsAsync())["auto"];
        reopened.EndTimestamp.Should().BeNull();
        reopened.SupersededById.Should().BeNull();
    }

    /// <summary>
    /// The successor candidates of a loop-mode span are the later spans of its line, not the suspensions
    /// between them.
    /// </summary>
    [Fact]
    public async Task LoadCandidatesAsync_ForALoopMode_ReadsTheLaterSpansOfItsLine()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), 2, "suspended", endHour: 3),
            Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Manual), 4, "manual", endHour: 5),
            Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Limited), 6, "limited", endHour: 7),
        ], WriteOrigin.Live);
        var loop = StateSpanSuccession.Key(nameof(StateSpanCategory.PumpMode), nameof(PumpModeState.Automatic), BatchDay.AddHours(1));
        var suspension = StateSpanSuccession.Key(nameof(StateSpanCategory.PumpMode), nameof(PumpModeState.Suspended), BatchDay.AddHours(1));

        var candidates = await StateSpanSuccession.LoadCandidatesAsync(_context, [loop, suspension], CancellationToken.None);

        candidates[loop].Select(s => s.LegacyId).Should().Equal("manual", "limited");
        candidates[suspension].Select(s => s.LegacyId).Should().Equal("suspended");
    }

    /// <summary>
    /// A pump-mode span that ends at its own start holds no time, so it ends no earlier span of its
    /// state; in other exclusive categories a zero-length span still ends the one before it.
    /// </summary>
    [Theory]
    [InlineData(StateSpanCategory.PumpMode, true)]
    [InlineData(StateSpanCategory.TemporaryTarget, false)]
    public async Task UpsertStateSpanAsync_AZeroLengthLaterSpan_EndsAnEarlierOneOnlyOutsidePumpMode(
        StateSpanCategory category, bool staysOpen)
    {
        var ahead = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertStateSpanAsync(new StateSpan
        {
            Category = category,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = ahead,
            EndTimestamp = ahead,
            OriginalId = "zero-length",
        }, WriteOrigin.Live);

        await _repository.UpsertStateSpanAsync(new StateSpan
        {
            Category = category,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = ahead.AddDays(-1),
            EndTimestamp = null,
            OriginalId = "earlier",
        }, WriteOrigin.Live);

        var earlier = (await _repository.GetStateSpansAsync(category: category)).Single(s => s.OriginalId == "earlier");
        earlier.EndTimestamp.Should().Be(staysOpen ? null : ahead);
    }

    [Fact]
    public async Task UpsertStateSpanAsync_NewTemporaryTarget_SupersedesExistingOpenTarget()
    {
        // Arrange
        var existingSpan = new StateSpan
        {
            Category = StateSpanCategory.TemporaryTarget,
            State = TemporaryTargetState.Active.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "AAPS",
            OriginalId = "old-target"
        };
        await _repository.UpsertStateSpanAsync(existingSpan, WriteOrigin.Live);

        // Act
        var newSpan = new StateSpan
        {
            Category = StateSpanCategory.TemporaryTarget,
            State = TemporaryTargetState.Active.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "AAPS",
            OriginalId = "new-target"
        };
        await _repository.UpsertStateSpanAsync(newSpan, WriteOrigin.Live);

        // Assert
        var allSpans = (await _repository.GetStateSpansAsync(
            category: StateSpanCategory.TemporaryTarget)).ToList();

        var oldSpan = allSpans.First(s => s.OriginalId == "old-target");
        oldSpan.EndTimestamp.Should().Be(new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc));
        oldSpan.SupersededById.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_NonExclusiveCategory_DoesNotSupersede()
    {
        // Arrange - Exercise is not an exclusive category
        var existingSpan = new StateSpan
        {
            Category = StateSpanCategory.Exercise,
            State = "Running",
            StartTimestamp = new DateTime(2026, 1, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "manual",
            OriginalId = "sleep-1"
        };
        await _repository.UpsertStateSpanAsync(existingSpan, WriteOrigin.Live);

        // Act - insert another sleep span
        var newSpan = new StateSpan
        {
            Category = StateSpanCategory.Exercise,
            State = "Sleeping",
            StartTimestamp = new DateTime(2026, 1, 2, 22, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "manual",
            OriginalId = "sleep-2"
        };
        await _repository.UpsertStateSpanAsync(newSpan, WriteOrigin.Live);

        // Assert - both should remain open
        var allSpans = (await _repository.GetStateSpansAsync(
            category: StateSpanCategory.Exercise)).ToList();

        allSpans.Should().HaveCount(2);
        allSpans.Should().AllSatisfy(s => s.EndTimestamp.Should().BeNull());
        allSpans.Should().AllSatisfy(s => s.SupersededById.Should().BeNull());
    }

    [Fact]
    public async Task UpsertStateSpanAsync_UpdateExisting_DoesNotTriggerSupersession()
    {
        // Arrange - insert a span
        var span = new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            EndTimestamp = null,
            Source = "nightscout",
            OriginalId = "override-to-update"
        };
        await _repository.UpsertStateSpanAsync(span, WriteOrigin.Live);

        // Act - upsert again with same OriginalId (update path)
        var updatedSpan = new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc),
            Source = "nightscout",
            OriginalId = "override-to-update"
        };
        await _repository.UpsertStateSpanAsync(updatedSpan, WriteOrigin.Live);

        // Assert - should update in place, no supersession
        var allSpans = (await _repository.GetStateSpansAsync(
            category: StateSpanCategory.Override)).ToList();

        allSpans.Should().HaveCount(1);
        allSpans[0].SupersededById.Should().BeNull();
        allSpans[0].EndTimestamp.Should().Be(new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task GetStateSpansAsync_ExcludesNonPrimaryDeduplicatedSpans()
    {
        var start = new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);
        var state = PumpModeState.Automatic.ToString();

        var primaryEntity = SpanEntity(_context.TenantId, StateSpanCategory.PumpMode, state, start, null);
        primaryEntity.Source = "primary";
        var duplicateEntity = SpanEntity(_context.TenantId, StateSpanCategory.PumpMode, state, start, null);
        duplicateEntity.Source = "duplicate";

        _context.StateSpans.AddRange(primaryEntity, duplicateEntity);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primaryEntity.Id, duplicateEntity.Id);

        var spans = (await _repository.GetStateSpansAsync()).ToList();

        spans.Should().ContainSingle().Which.Source.Should().Be("primary");
    }

    [Fact]
    public async Task GetActivityStateSpansAsync_ExcludesNonPrimaryDeduplicatedSpans()
    {
        var start = new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);
        var primaryEntity = SpanEntity(_context.TenantId, StateSpanCategory.Exercise, "Running", start, null);
        primaryEntity.Source = "primary";
        var duplicateEntity = SpanEntity(_context.TenantId, StateSpanCategory.Exercise, "Running", start, null);
        duplicateEntity.Source = "duplicate";

        _context.StateSpans.AddRange(primaryEntity, duplicateEntity);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primaryEntity.Id, duplicateEntity.Id);

        var spans = await _repository.GetActivityStateSpansAsync();

        spans.Should().ContainSingle().Which.Source.Should().Be("primary");
        (await _repository.CountActivityStateSpansAsync(null, null)).Should().Be(1);
        (await _repository.CountActivityStateSpansAsync(start, start)).Should().Be(1);
        (await _repository.CountActivityStateSpansAsync(start.AddMinutes(1), null)).Should().Be(0);
    }

    [Fact]
    public async Task GetActiveAtAsync_ExcludesNonPrimaryDeduplicatedSpans()
    {
        var primaryEntity = SpanEntity(_context.TenantId, StateSpanCategory.Override, "Custom",
            new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc), null);
        primaryEntity.Source = "primary";
        var duplicateEntity = SpanEntity(_context.TenantId, StateSpanCategory.Override, "Custom",
            new DateTime(2026, 1, 1, 9, 0, 20, DateTimeKind.Utc), null);
        duplicateEntity.Source = "duplicate";

        _context.StateSpans.AddRange(primaryEntity, duplicateEntity);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primaryEntity.Id, duplicateEntity.Id);

        var active = await _repository.GetActiveAtAsync(
            StateSpanCategory.Override, null, new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));

        active.Should().NotBeNull();
        active!.Source.Should().Be("primary");
    }

    [Fact]
    public async Task GetByCategories_ExcludesNonPrimaryDeduplicatedSpans()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var carriedPrimary = SpanEntity(TestTenantId, StateSpanCategory.Override, "Custom", from.AddHours(-2), null);
        carriedPrimary.Source = "primary";
        var carriedDuplicate = SpanEntity(TestTenantId, StateSpanCategory.Override, "Custom", from.AddHours(-1), null);
        carriedDuplicate.Source = "duplicate";
        var windowPrimary = SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Automatic", from.AddHours(1), null);
        windowPrimary.Source = "primary";
        var windowDuplicate = SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Automatic", from.AddHours(1).AddSeconds(10), null);
        windowDuplicate.Source = "duplicate";

        _context.StateSpans.AddRange(carriedPrimary, carriedDuplicate, windowPrimary, windowDuplicate);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, carriedPrimary.Id, carriedDuplicate.Id);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, windowPrimary.Id, windowDuplicate.Id);

        var result = await _repository.GetByCategories(
            [StateSpanCategory.Override, StateSpanCategory.PumpMode], from, from.AddDays(1));

        result[StateSpanCategory.Override].Should().ContainSingle().Which.Source.Should().Be("primary");
        result[StateSpanCategory.PumpMode].Should().ContainSingle().Which.Source.Should().Be("primary");
    }

    // --- GetActiveAtAsync ---

    private static StateSpanEntity SpanEntity(
        Guid tenantId,
        StateSpanCategory category,
        string state,
        DateTime start,
        DateTime? end)
        => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Category = category.ToString(),
            State = state,
            StartTimestamp = start,
            EndTimestamp = end,
            Source = "test",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

    [Fact]
    public async Task GetNewestPumpSuspensionAsync_reads_the_last_real_suspension_by_the_instant()
    {
        var at = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        var older = SpanEntity(TestTenantId, StateSpanCategory.PumpMode, "Suspended", at.AddDays(-50), at.AddDays(-49));
        var newest = SpanEntity(TestTenantId, StateSpanCategory.PumpMode, "suspended", at.AddDays(-40), at.AddDays(-39));
        var none = SpanEntity(TestTenantId, StateSpanCategory.PumpMode, "Suspended", at.AddDays(-30), at.AddDays(-30));
        var loopMode = SpanEntity(TestTenantId, StateSpanCategory.PumpMode, "Automatic", at.AddDays(-20), null);
        var later = SpanEntity(TestTenantId, StateSpanCategory.PumpMode, "Suspended", at.AddHours(1), null);
        _context.StateSpans.AddRange(older, newest, none, loopMode, later);
        await _context.SaveChangesAsync();

        var result = await _repository.GetNewestPumpSuspensionAsync(at);

        result!.StartTimestamp.Should().Be(newest.StartTimestamp);
        (await _repository.GetNewestPumpSuspensionAsync(at.AddDays(-60))).Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_returns_null_when_no_rows()
    {
        var result = await _repository.GetActiveAtAsync(
            StateSpanCategory.Override,
            state: null,
            at: new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_returns_active_span_with_null_end()
    {
        var start = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Override, "Custom", start, end: null));
        await _context.SaveChangesAsync();

        var result = await _repository.GetActiveAtAsync(
            StateSpanCategory.Override,
            state: null,
            at: new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.StartTimestamp.Should().Be(start);
    }

    [Fact]
    public async Task GetActiveAtAsync_returns_active_span_with_future_end()
    {
        var start = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 4, 30, 14, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Exercise, "Sleeping", start, end));
        await _context.SaveChangesAsync();

        var result = await _repository.GetActiveAtAsync(
            StateSpanCategory.Exercise,
            state: null,
            at: new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.EndTimestamp.Should().Be(end);
    }

    [Fact]
    public async Task GetActiveAtAsync_returns_null_when_none_active()
    {
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Exercise, "Sleeping",
            new DateTime(2026, 4, 30, 6, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 4, 30, 7, 0, 0, DateTimeKind.Utc)));
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Exercise, "Sleeping",
            new DateTime(2026, 4, 30, 14, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 4, 30, 15, 0, 0, DateTimeKind.Utc)));
        await _context.SaveChangesAsync();

        var result = await _repository.GetActiveAtAsync(
            StateSpanCategory.Exercise,
            state: null,
            at: new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_picks_latest_start_when_overlapping()
    {
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Exercise, "A",
            new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 4, 30, 14, 0, 0, DateTimeKind.Utc)));
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Exercise, "B",
            new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 4, 30, 13, 0, 0, DateTimeKind.Utc)));
        await _context.SaveChangesAsync();

        var result = await _repository.GetActiveAtAsync(
            StateSpanCategory.Exercise,
            state: null,
            at: new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result!.State.Should().Be("B");
    }

    [Fact]
    public async Task GetActiveAtAsync_filters_by_state_when_provided()
    {
        var at = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Exercise, "A",
            new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 4, 30, 14, 0, 0, DateTimeKind.Utc)));
        await _context.SaveChangesAsync();

        var matching = await _repository.GetActiveAtAsync(
            StateSpanCategory.Exercise, state: "A", at, CancellationToken.None);
        var nonMatching = await _repository.GetActiveAtAsync(
            StateSpanCategory.Exercise, state: "B", at, CancellationToken.None);

        matching.Should().NotBeNull();
        nonMatching.Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_end_is_exclusive()
    {
        var end = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            _context.TenantId, StateSpanCategory.Exercise, "A",
            new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc),
            end));
        await _context.SaveChangesAsync();

        var result = await _repository.GetActiveAtAsync(
            StateSpanCategory.Exercise, state: null, at: end, CancellationToken.None);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, "target")]
    [InlineData(19, "target")]
    [InlineData(20, null)]
    [InlineData(39, null)]
    [InlineData(40, "next")]
    [InlineData(59, "next")]
    [InlineData(70, null)]
    public async Task GetActiveAtAsync_ATargetRunsUntilItsCancel_AndTheNextUntilItsOwnEnd(int minute, string? running)
    {
        var start = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        foreach (var (id, state, from, to) in new (string, string, int, int?)[]
                 { ("target", "Active", 0, 60), ("cancel", "Cancelled", 20, null), ("next", "Active", 40, 70) })
        {
            var span = SpanEntity(
                TestTenantId, StateSpanCategory.TemporaryTarget, state, start.AddMinutes(from),
                to is { } end ? start.AddMinutes(end) : null);
            span.LegacyId = id;
            _context.StateSpans.Add(span);
        }
        await _context.SaveChangesAsync();

        foreach (var state in new[] { null, "Active" })
            (await _repository.GetActiveAtAsync(StateSpanCategory.TemporaryTarget, state, start.AddMinutes(minute)))
                ?.OriginalId.Should().Be(running);
        (await _repository.GetActiveAtAsync(StateSpanCategory.TemporaryTarget, null, start.AddMinutes(minute)) is null)
            .Should().Be(running is null);
        (await _repository.GetActiveAtAsync(StateSpanCategory.TemporaryTarget, "Cancelled", start.AddMinutes(minute)))
            .Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_ACancelAtTheStartOfATargetLeavesItRunning()
    {
        var start = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.TemporaryTarget, "Active", start, start.AddHours(1)));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.TemporaryTarget, "Cancelled", start, end: null));
        await _context.SaveChangesAsync();

        (await _repository.GetActiveAtAsync(StateSpanCategory.TemporaryTarget, null, start.AddMinutes(5)))!
            .State.Should().Be("Active");
    }

    [Theory]
    [InlineData(StateSpanCategory.Illness)]
    [InlineData(StateSpanCategory.Travel)]
    [InlineData(StateSpanCategory.Override)]
    public async Task GetActiveAtAsync_ASpanAPersonEndsIsStillActiveAfterThreeWeeks(StateSpanCategory category)
    {
        var start = new DateTime(2026, 4, 1, 9, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(TestTenantId, category, "Custom", start, end: null));
        await _context.SaveChangesAsync();

        (await _repository.GetActiveAtAsync(category, null, start.AddDays(21))).Should().NotBeNull();
    }

    private static readonly DateTime LimitedAt = new(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Spans of one category as the hours before <see cref="LimitedAt"/> that each starts and ends, with no end
    /// where that is null.
    /// </summary>
    private async Task StoreLimitedAsync(StateSpanCategory category, params (string State, double Start, double? End)[] spans)
    {
        _context.StateSpans.AddRange(spans.Select(s => SpanEntity(
            TestTenantId, category, s.State, LimitedAt.AddHours(-s.Start),
            s.End is { } end ? LimitedAt.AddHours(-end) : null)));
        await _context.SaveChangesAsync();
    }

    private async Task<(string? Active, bool Unknown)> ReadLimitedAsync(StateSpanCategory category, string? state = null) =>
        ((await _repository.GetActiveAtAsync(category, state, LimitedAt))?.State,
            await _repository.IsOverrunAtAsync(category, state, LimitedAt));

    [Theory]
    [InlineData(StateSpanCategory.Exercise, 23.99, true)]
    [InlineData(StateSpanCategory.Exercise, 24, true)]
    [InlineData(StateSpanCategory.Exercise, 24.01, false)]
    [InlineData(StateSpanCategory.PumpConnectivity, 24, true)]
    [InlineData(StateSpanCategory.PumpConnectivity, 24.01, false)]
    public async Task AnOpenSpanIsActiveForItsLongestRunAndUnknownAfterIt(
        StateSpanCategory category, double hoursAgo, bool active)
    {
        await StoreLimitedAsync(category, ("A", hoursAgo, null));

        (await ReadLimitedAsync(category)).Should().Be((active ? "A" : null, !active));
        (await ReadLimitedAsync(category, "A")).Should().Be((active ? "A" : null, !active));
        (await ReadLimitedAsync(category, "B")).Should().Be(((string?)null, false));
    }

    private async Task<string> ReadOpenAsync(StateSpanCategory category) =>
        string.Join(',', (await _repository.GetOpenAtAsync(category, LimitedAt)).Select(s => s.State));

    [Fact]
    public async Task TheOpenSpansAreThoseWithinTheLongestRunAndAnOlderOneNothingFollowed()
    {
        await StoreLimitedAsync(StateSpanCategory.Exercise, ("old", 100, null), ("newest", 30, null));
        await StoreLimitedAsync(StateSpanCategory.PumpConnectivity, ("other", 1, null));
        (await ReadOpenAsync(StateSpanCategory.Exercise)).Should().Be("newest");

        await StoreLimitedAsync(StateSpanCategory.Exercise, ("ended", 25, 24.5));
        (await ReadOpenAsync(StateSpanCategory.Exercise)).Should().BeEmpty("a later exercise ended");

        await StoreLimitedAsync(
            StateSpanCategory.Exercise, ("day", 24, null), ("short", 2, null), ("done", 1, 0.5), ("ahead", -1, null));
        (await ReadOpenAsync(StateSpanCategory.Exercise)).Should().Be("short,day");
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise, true)]
    [InlineData(StateSpanCategory.PumpConnectivity, true)]
    [InlineData(StateSpanCategory.Illness, false)]
    public async Task AnUploadWithNoEndKeepsAnEndOnlyWhereItsSourcesDoNotAlwaysSendOne(StateSpanCategory category, bool keeps)
    {
        StateSpan Uploaded(DateTime? end) => new()
        {
            Category = category,
            State = "A",
            StartTimestamp = LimitedAt.AddHours(-30),
            EndTimestamp = end,
            Source = "pump",
            OriginalId = "pump-1",
        };
        var stored = await _repository.UpsertStateSpanAsync(Uploaded(null), WriteOrigin.Live);
        stored.EndTimestamp = LimitedAt.AddHours(-29);
        await _repository.UpdateStateSpanAsync(stored.Id!, stored, WriteOrigin.Live);

        var again = await _repository.UpsertStateSpanAsync(Uploaded(null), WriteOrigin.Live);
        again.EndTimestamp.Should().Be(keeps ? LimitedAt.AddHours(-29) : null);
        (await ReadOpenAsync(category)).Should().Be(keeps ? "" : "A");

        (await _repository.UpsertStateSpanAsync(Uploaded(LimitedAt.AddHours(-28)), WriteOrigin.Live))
            .EndTimestamp.Should().Be(LimitedAt.AddHours(-28), "the source's own end is newer");
    }

    [Fact]
    public async Task AnEndGivenToAnOverrunSpanMakesItKnown()
    {
        await StoreLimitedAsync(StateSpanCategory.Exercise, ("A", 30, null));
        var span = (await _repository.GetOpenAtAsync(StateSpanCategory.Exercise, LimitedAt)).Single();
        span.EndTimestamp = LimitedAt.AddHours(-29);

        await _repository.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live);

        (await ReadLimitedAsync(StateSpanCategory.Exercise)).Should().Be(((string?)null, false));
        (await ReadOpenAsync(StateSpanCategory.Exercise)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StateSpanCategory.Illness)]
    [InlineData(StateSpanCategory.Travel)]
    [InlineData(StateSpanCategory.Override)]
    [InlineData(StateSpanCategory.DataExclusion)]
    [InlineData(StateSpanCategory.Motion)]
    [InlineData(StateSpanCategory.LoopSuspension)]
    public async Task AnOpenSpanOfACategoryWithNoLongestRunIsNeverUnknown(StateSpanCategory category)
    {
        await StoreLimitedAsync(category, ("A", 24 * 21, null));

        (await ReadLimitedAsync(category)).Should().Be(("A", false));
    }

    [Fact]
    public async Task ASpanWithAnEndIsActiveToIt_AlsoBeforeAnOpenOnePastItsLongestRun()
    {
        await StoreLimitedAsync(StateSpanCategory.Exercise, ("Closed", 40, -1), ("Open", 30, null));

        (await ReadLimitedAsync(StateSpanCategory.Exercise)).Active.Should().Be("Closed");
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(3.0)]
    public async Task ALaterStartOfTheCategoryMakesAnOpenSpanKnownToBeOver(double laterEnd)
    {
        await StoreLimitedAsync(StateSpanCategory.Exercise, ("A", 30, null), ("B", 3, laterEnd));

        (await ReadLimitedAsync(StateSpanCategory.Exercise)).Should().Be(((string?)null, false));
        (await ReadLimitedAsync(StateSpanCategory.Exercise, "A")).Should().Be(((string?)null, false));
    }

    [Fact]
    public async Task ASpanThatStartsAfterTheInstantOrWithTheOpenOneLeavesItUnknown()
    {
        await StoreLimitedAsync(StateSpanCategory.Exercise, ("A", 30, null), ("B", 30, 29), ("C", -1, null));

        (await ReadLimitedAsync(StateSpanCategory.Exercise)).Should().Be(((string?)null, true));
    }

    [Fact]
    public async Task AnOpenSpanWithinItsLongestRunIsActiveBesideANewerOneThatHasEnded()
    {
        await StoreLimitedAsync(StateSpanCategory.Exercise, ("A", 5, null), ("B", 3, 2));

        (await ReadLimitedAsync(StateSpanCategory.Exercise)).Should().Be(("A", false));
    }

    [Theory]
    [InlineData("Cancelled", true)]
    [InlineData("Active", false)]
    public async Task GetActiveAtAsync_AHiddenCopyDoesNotDecideWhetherATargetRuns(string hiddenState, bool running)
    {
        var start = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        var target = SpanEntity(TestTenantId, StateSpanCategory.TemporaryTarget, "Active", start, start.AddHours(1));
        var cancel = SpanEntity(TestTenantId, StateSpanCategory.TemporaryTarget, "Cancelled", start.AddMinutes(10), end: null);
        var copy = SpanEntity(
            TestTenantId, StateSpanCategory.TemporaryTarget, hiddenState, start.AddMinutes(10).AddSeconds(20), start.AddHours(1));
        var shown = running ? target : cancel;
        _context.StateSpans.AddRange(target, copy);
        if (!running)
            _context.StateSpans.Add(cancel);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, shown.Id, copy.Id);

        var active = await _repository.GetActiveAtAsync(StateSpanCategory.TemporaryTarget, null, start.AddMinutes(30));

        (active is not null).Should().Be(running);
    }

    private static StateSpan ExerciseWithNoDuration(string id, DateTime start, string? source, string notes = "edited") =>
        Nocturne.Infrastructure.Data.Mappers.ActivityStateSpanMapper.ToStateSpan(new Activity
        {
            Id = id,
            Type = "exercise",
            Mills = start.ToMills(),
            DataSource = source,
            Notes = notes,
        });

    private async Task<DateTime> RunningExerciseAsync(string id, string? source)
    {
        var start = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        var span = SpanEntity(TestTenantId, StateSpanCategory.Exercise, "Exercise", start, end: null);
        span.LegacyId = id;
        span.Source = source;
        _context.StateSpans.Add(span);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return start;
    }

    [Theory]
    [InlineData("tandem-connector", null)]
    [InlineData("uploader", "uploader")]
    [InlineData(null, null)]
    public async Task UpdateActivityStateSpanAsync_WithNoDuration_LeavesARunningExerciseRunning(string? stored, string? sent)
    {
        var start = await RunningExerciseAsync("exercise-1", stored);

        await _repository.UpdateActivityStateSpanAsync(
            "exercise-1", ExerciseWithNoDuration("exercise-1", start, sent), WriteOrigin.Live);

        var row = (await RowsForAsync("exercise-1")).Single();
        row.EndTimestamp.Should().BeNull();
        row.MetadataJson.Should().Contain("edited");
    }

    [Theory]
    [InlineData("uploader", "uploader", true)]
    [InlineData("tandem-connector", "uploader", false)]
    [InlineData("tandem-connector", null, false)]
    [InlineData(null, null, false)]
    public async Task CreateActivitiesAsStateSpansAsync_WithNoDuration_ClosesOnlyTheWritersOwnRunningExercise(
        string? stored, string? sent, bool closes)
    {
        var start = await RunningExerciseAsync("exercise-1", stored);

        await _repository.CreateActivitiesAsStateSpansAsync(
            [ExerciseWithNoDuration("exercise-1", start, sent)], WriteOrigin.Live);

        (await RowsForAsync("exercise-1")).Single().EndTimestamp.Should().Be(closes ? start : (DateTime?)null);
    }

    private static readonly DateTime ActivityStart = new(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);

    private static StateSpan AsActivity(string type, double? duration, int laterBy = 0, string? source = null) =>
        ActivityStateSpanMapper.ToStateSpan(new Activity
        {
            Id = "activity-1",
            Type = type,
            Mills = ActivityStart.AddMinutes(laterBy).ToMills(),
            Duration = duration,
            DataSource = source,
            Notes = "edited",
        });

    private async Task<StateSpanEntity> StoredActivityAsync(
        StateSpanCategory category, int? minutes, string? source = DataSources.GlookoConnector)
    {
        var row = SpanEntity(
            TestTenantId, category, "stored", ActivityStart, minutes is { } length ? ActivityStart.AddMinutes(length) : null);
        (row.LegacyId, row.Source) = ("activity-1", source);
        _context.StateSpans.Add(row);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return row;
    }

    private async Task<StateSpanEntity> WrittenOverAsync(StateSpan activity, bool upload)
    {
        if (upload)
            await _repository.CreateActivitiesAsStateSpansAsync([activity], WriteOrigin.Live);
        else
            await _repository.UpdateActivityStateSpanAsync("activity-1", activity, WriteOrigin.Live);
        _context.ChangeTracker.Clear();
        return (await RowsForAsync("activity-1")).Single();
    }

    private void WriteAs(string writer)
    {
        _auditContext.IsSystem = writer == "connector";
        if (writer == "app")
            (_auditContext.AuthType, _auditContext.TokenId) = (nameof(Nocturne.Core.Models.Authorization.AuthType.DirectGrant), Guid.NewGuid());
    }

    public static TheoryData<string, bool, StateSpanCategory, string, double?, int> ActivitiesWithoutALength()
    {
        var data = new TheoryData<string, bool, StateSpanCategory, string, double?, int>();
        foreach (var (writer, upload) in new[] { ("person", false), ("person", true), ("app", false), ("app", true), ("connector", true) })
        {
            data.Add(writer, upload, StateSpanCategory.Exercise, "exercise", null, 0);
            data.Add(writer, upload, StateSpanCategory.Exercise, "exercise", 0, 20);
            data.Add(writer, upload, StateSpanCategory.Illness, "illness", null, 0);
            data.Add(writer, upload, StateSpanCategory.Travel, "travel", null, 20);
            data.Add(writer, upload, StateSpanCategory.Exercise, "illness", null, 0);
            data.Add(writer, upload, StateSpanCategory.Illness, "exercise", null, 0);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ActivitiesWithoutALength))]
    public async Task AnActivitySentWithoutADuration_KeepsTheLengthOfTheOneItIsWrittenOver(
        string writer, bool upload, StateSpanCategory stored, string type, double? duration, int laterBy)
    {
        await StoredActivityAsync(stored, 45);
        WriteAs(writer);

        var row = await WrittenOverAsync(AsActivity(type, duration, laterBy), upload);

        (row.StartTimestamp, row.EndTimestamp).Should().Be(
            (ActivityStart.AddMinutes(laterBy), ActivityStart.AddMinutes(laterBy + 45)));
        row.MetadataJson.Should().Contain("edited");
        if (laterBy == 0)
            (row.EditedFields ?? []).Should().NotContain(["Timestamp", "EndTimestamp"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnActivitySentWithADuration_TakesIt(bool upload)
    {
        await StoredActivityAsync(StateSpanCategory.Exercise, 45);
        WriteAs("app");

        (await WrittenOverAsync(AsActivity("exercise", 30), upload)).EndTimestamp.Should().Be(ActivityStart.AddMinutes(30));
    }

    /// <summary>The writer's own upload is an edit of what it sent before, as another's is.</summary>
    [Fact]
    public async Task AnUploadersOwnEndedExerciseSentAgainWithoutADuration_KeepsItsLength()
    {
        await StoredActivityAsync(StateSpanCategory.Exercise, 45, "uploader");
        WriteAs("app");

        (await WrittenOverAsync(AsActivity("exercise", null, source: "uploader"), upload: true))
            .EndTimestamp.Should().Be(ActivityStart.AddMinutes(45));
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise, 0, "exercise", 0)]
    [InlineData(StateSpanCategory.Exercise, 0, "illness", null)]
    [InlineData(StateSpanCategory.Illness, null, "illness", null)]
    [InlineData(StateSpanCategory.Illness, null, "exercise", 0)]
    [InlineData(StateSpanCategory.Motion, 45, "motion-class", null)]
    [InlineData(StateSpanCategory.Motion, 45, "exercise", 0)]
    public async Task ARecordWithNoLengthToKeep_EndsAsANewOneDoes(StateSpanCategory stored, int? minutes, string type, int? expected)
    {
        await StoredActivityAsync(stored, minutes);
        WriteAs("app");

        (await WrittenOverAsync(AsActivity(type, null), upload: false)).EndTimestamp
            .Should().Be(expected is { } length ? ActivityStart.AddMinutes(length) : (DateTime?)null);
    }

    [Fact]
    public async Task ASourceThatSendsNoDuration_LeavesTheEndOfAnExerciseWhoseStartAPersonMoved()
    {
        await StoredActivityAsync(StateSpanCategory.Exercise, 45);
        var moved = AsActivity("exercise", 25, laterBy: 20);
        (await WrittenOverAsync(moved, upload: false)).EditedFields.Should().Contain("Timestamp").And.NotContain("EndTimestamp");
        WriteAs("connector");

        for (var i = 0; i < 3; i++)
        {
            var row = await WrittenOverAsync(AsActivity("exercise", null), upload: true);
            (row.StartTimestamp, row.EndTimestamp).Should().Be((ActivityStart.AddMinutes(20), ActivityStart.AddMinutes(45)));
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(30d, true)]
    [InlineData(30.005, true)]
    [InlineData(30.02, false)]
    public async Task ALengthAPersonGave_StaysTheirsWhenAnAppMovesTheExerciseWithIt(double? duration, bool theirs)
    {
        await StoredActivityAsync(StateSpanCategory.Exercise, 45);
        await WrittenOverAsync(AsActivity("exercise", 30), upload: false);
        WriteAs("app");
        (await WrittenOverAsync(AsActivity("exercise", duration, laterBy: 20), upload: false)).EditedFields!
            .Contains("EndTimestamp").Should().Be(theirs);
        WriteAs("connector");

        var row = await WrittenOverAsync(AsActivity("exercise", 45), upload: true);

        row.StartTimestamp.Should().Be(ActivityStart);
        row.EndTimestamp.Should().BeCloseTo(ActivityStart.AddMinutes(theirs ? 30 : 45), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task OneIdSentTwiceInABatch_KeepsTheLengthTheFirstGave()
    {
        WriteAs("app");
        StateSpan[] sent = [AsActivity("exercise", 30), AsActivity("exercise", null)];

        await _repository.CreateActivitiesAsStateSpansAsync(sent, WriteOrigin.Live);

        (await RowsForAsync("activity-1")).Single().EndTimestamp.Should().Be(ActivityStart.AddMinutes(30));
        sent[1].EndTimestamp.Should().Be(ActivityStart, "what was sent is not changed, since it can be written again");
    }

    [Fact]
    public async Task CreateActivitiesAsStateSpansAsync_AnExerciseSentAgainWithADuration_TakesItsEnd()
    {
        var start = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        StateSpan Sent(double? duration) => Nocturne.Infrastructure.Data.Mappers.ActivityStateSpanMapper.ToStateSpan(new Activity
        {
            Id = "activity-exercise-1",
            Type = "exercise",
            Mills = start.ToMills(),
            Duration = duration,
            DataSource = "uploader",
        });

        await _repository.CreateActivitiesAsStateSpansAsync([Sent(null)], WriteOrigin.Live);
        (await RowsForAsync("activity-exercise-1")).Single().EndTimestamp.Should().Be(start);

        await _repository.CreateActivitiesAsStateSpansAsync([Sent(30)], WriteOrigin.Live);
        (await RowsForAsync("activity-exercise-1")).Single().EndTimestamp.Should().Be(start.AddMinutes(30));
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("Cancelled")]
    public async Task GetByCategories_ATargetEndedBeforeTheWindow_IsNotReadIntoItByItsPlannedEnd(string laterState)
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.TemporaryTarget, "Active", from.AddHours(-2), from.AddHours(2)));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.TemporaryTarget, laterState, from.AddHours(-1), from.AddMinutes(-30)));
        await _context.SaveChangesAsync();

        (await _repository.GetByCategories([StateSpanCategory.TemporaryTarget], from, from.AddDays(1)))
            [StateSpanCategory.TemporaryTarget].Should().BeEmpty();
    }

    [Fact]
    public async Task GetByCategories_OpenSpansBeforeTheWindow_ExclusiveCategoriesCarryInOnlyTheOneInEffect()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 1; i <= 50; i++)
            _context.StateSpans.Add(SpanEntity(
                TestTenantId, StateSpanCategory.Override, "Custom", from.AddHours(-i), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.Override, "Custom", from.AddHours(1), end: null));
        foreach (var (state, days) in new[]
                 { ("Automatic", 30), ("Automatic", 20), ("Suspended", 40), ("Suspended", 2) })
            _context.StateSpans.Add(SpanEntity(
                TestTenantId, StateSpanCategory.PumpMode, state, from.AddDays(-days), end: null));
        foreach (var (state, days) in new[] { ("Default", 5), ("Weekend", 3) })
            _context.StateSpans.Add(SpanEntity(
                TestTenantId, StateSpanCategory.TemporaryTarget, state, from.AddDays(-days), end: null));
        await _context.SaveChangesAsync();

        var result = await _repository.GetByCategories(
            [StateSpanCategory.Override, StateSpanCategory.PumpMode, StateSpanCategory.TemporaryTarget],
            from, from.AddDays(1));

        result[StateSpanCategory.Override].Select(s => s.StartTimestamp)
            .Should().BeEquivalentTo([from.AddHours(1), from.AddHours(-1)]);
        result[StateSpanCategory.PumpMode].Select(s => (s.State, s.StartTimestamp))
            .Should().BeEquivalentTo([("Automatic", from.AddDays(-20)), ("Suspended", from.AddDays(-2))]);
        result[StateSpanCategory.TemporaryTarget].Select(s => (s.State, s.StartTimestamp))
            .Should().BeEquivalentTo([("Weekend", from.AddDays(-3))]);
    }

    [Fact]
    public async Task GetByCategories_AnOpenLoopSuspensionBehindANewerClosedOne_IsCarriedIn()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.LoopSuspension, "Suspended", from.AddDays(-5), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.LoopSuspension, "Suspended", from.AddDays(-3), from.AddDays(-2)));
        await _context.SaveChangesAsync();

        (await _repository.GetByCategories([StateSpanCategory.LoopSuspension], from, from.AddDays(1)))
            [StateSpanCategory.LoopSuspension].Select(s => s.StartTimestamp).Should().Equal(from.AddDays(-5));
    }

    [Fact]
    public async Task GetByCategories_OpenSpanBehindANewerClosedSpan_IsNotCarriedIn()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Suspended", from.AddDays(-40), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Suspended", from.AddDays(-2), from.AddHours(1)));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Automatic", from.AddDays(-30), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.TemporaryTarget, "Default", from.AddDays(-5), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.TemporaryTarget, "Weekend", from.AddDays(-3), from.AddDays(-2)));
        await _context.SaveChangesAsync();

        var result = await _repository.GetByCategories(
            [StateSpanCategory.PumpMode, StateSpanCategory.TemporaryTarget], from, from.AddDays(1));

        result[StateSpanCategory.PumpMode].Select(s => (s.State, s.StartTimestamp))
            .Should().BeEquivalentTo([("Suspended", from.AddDays(-2)), ("Automatic", from.AddDays(-30))]);
        result[StateSpanCategory.TemporaryTarget].Should().BeEmpty();
    }

    /// <summary>
    /// The loop modes are one line, so an open Limited span behind a later closed Manual span is not in
    /// effect, while a suspension, on its own line, leaves an open loop mode in effect.
    /// </summary>
    [Fact]
    public async Task GetByCategories_PumpModeCarryIn_IsPerLine()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Limited", from.AddDays(-30), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Manual", from.AddDays(-3), from.AddDays(-2)));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Suspended", from.AddDays(-40), end: null));
        await _context.SaveChangesAsync();

        var result = await _repository.GetByCategories([StateSpanCategory.PumpMode], from, from.AddDays(1));

        result[StateSpanCategory.PumpMode].Select(s => (s.State, s.StartTimestamp))
            .Should().BeEquivalentTo([("Suspended", from.AddDays(-40))]);
    }

    /// <summary>An open loop mode stays in effect beside a later closed suspension.</summary>
    [Fact]
    public async Task GetByCategories_OpenLoopModeBesideALaterClosedSuspension_IsCarriedIn()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Automatic", from.AddDays(-30), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Suspended", from.AddDays(-3), from.AddDays(-2)));
        await _context.SaveChangesAsync();

        var result = await _repository.GetByCategories([StateSpanCategory.PumpMode], from, from.AddDays(1));

        result[StateSpanCategory.PumpMode].Select(s => (s.State, s.StartTimestamp))
            .Should().BeEquivalentTo([("Automatic", from.AddDays(-30))]);
    }

    /// <summary>A later span of the line that ends at its own start ends nothing, so the open one stays in effect.</summary>
    [Theory]
    [InlineData("Automatic")]
    [InlineData("Manual")]
    public async Task GetByCategories_ALaterSpanEndingAtItsOwnStart_DoesNotHideTheOpenOne(string zeroLength)
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, "Automatic", from.AddDays(-30), end: null));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.PumpMode, zeroLength, from.AddDays(-2), from.AddDays(-2)));
        await _context.SaveChangesAsync();

        var result = await _repository.GetByCategories([StateSpanCategory.PumpMode], from, from.AddDays(1));

        result[StateSpanCategory.PumpMode].Select(s => (s.State, s.StartTimestamp))
            .Should().BeEquivalentTo([("Automatic", from.AddDays(-30))]);
    }

    [Fact]
    public async Task GetByCategories_OpenSpansBeforeTheWindowWithTheSameStart_CarryInTheHigherId()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (state, id) in new[] { ("Higher", 2), ("Lower", 1) })
        {
            var span = SpanEntity(TestTenantId, StateSpanCategory.TemporaryTarget, state, from.AddDays(-1), end: null);
            span.Id = Guid.Parse($"00000000-0000-0000-0000-{id:D12}");
            _context.StateSpans.Add(span);
        }
        await _context.SaveChangesAsync();

        var targets = (await _repository.GetByCategories(
            [StateSpanCategory.TemporaryTarget], from, from.AddDays(1)))[StateSpanCategory.TemporaryTarget];

        targets.Select(s => s.State).Should().Equal("Higher");
    }

    [Fact]
    public async Task GetByCategories_OpenOverridesFromSeveralSourcesBeforeTheWindow_CarryInOnlyTheNewest()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (source, state, days) in new[]
                 {
                     ("Loop", "Exercise", 10),
                     ("loop://iPhone", "Exercise", 10),
                     ("Loop (via remote command)", "Pre-Meal", 1),
                 })
        {
            var span = SpanEntity(TestTenantId, StateSpanCategory.Override, state, from.AddDays(-days), end: null);
            span.Source = source;
            _context.StateSpans.Add(span);
        }
        await _context.SaveChangesAsync();

        var overrides = (await _repository.GetByCategories(
            [StateSpanCategory.Override], from, from.AddDays(1)))[StateSpanCategory.Override];

        overrides.Select(s => (s.Source, s.State)).Should().Equal(("Loop (via remote command)", "Pre-Meal"));
    }

    [Fact]
    public async Task GetByCategories_OpenSpansBeforeTheWindow_OverlappingCategoriesCarryInUpToTheCap()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 1; i <= 15; i++)
            _context.StateSpans.Add(SpanEntity(
                TestTenantId, StateSpanCategory.Exercise, "Active", from.AddHours(-i), end: null));
        await _context.SaveChangesAsync();

        var exercise = (await _repository.GetByCategories(
            [StateSpanCategory.Exercise], from, from.AddDays(1)))[StateSpanCategory.Exercise];

        exercise.Select(s => s.StartTimestamp)
            .Should().BeEquivalentTo(Enumerable.Range(1, 10).Select(i => from.AddHours(-i)));
        _logger.Verify(
            l => l.Log(
                LogLevel.Debug,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task GetByCategory_RangeOverlappingMoreThanAHundredSpans_ReturnsAllNewestFirst()
    {
        var from = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 150; i++)
            _context.StateSpans.Add(SpanEntity(
                TestTenantId, StateSpanCategory.Override, "Pre-Meal",
                from.AddMinutes(i), from.AddMinutes(i).AddSeconds(30)));
        _context.StateSpans.Add(SpanEntity(
            TestTenantId, StateSpanCategory.Exercise, "Running", from, from.AddMinutes(1)));
        await _context.SaveChangesAsync();

        var overrides = (await _repository.GetByCategory(
            StateSpanCategory.Override, from, from.AddHours(3))).ToList();

        overrides.Should().HaveCount(150);
        overrides.Select(s => s.StartTimestamp).Should().BeInDescendingOrder();
    }

    // --- Soft-delete re-creation guard ---

    private static StateSpan ConnectorSpan() => new()
    {
        Category = StateSpanCategory.Exercise,
        State = "Running",
        StartTimestamp = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc),
        EndTimestamp = new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc),
        Source = "glooko-connector",
        OriginalId = "glooko-exercise-1"
    };

    /// <summary>Primary keys of every row carrying <paramref name="originalId"/>, deleted included.</summary>
    private Task<List<StateSpanEntity>> RowsForAsync(string originalId) =>
        _context.StateSpans.AsNoTracking().IgnoreQueryFilters()
            .Where(s => s.LegacyId == originalId)
            .ToListAsync();

    [Fact]
    public async Task UserDeletedSpan_IsNotRecreatedByTheNextConnectorSync()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var originalRowId = (await RowsForAsync("glooko-exercise-1")).Single().Id;

        var deleted = await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);
        deleted.Should().NotBeEmpty();

        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Exercise))
            .Should().BeEmpty("the delete must survive the next sync");

        var rows = await RowsForAsync("glooko-exercise-1");
        rows.Should().ContainSingle("the resync must not insert a second row")
            .Which.Id.Should().Be(originalRowId);
        rows[0].DeletedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(null, "nocturne")]
    [InlineData("glooko-exercise-1", "nightscout")]
    public async Task UpdateActivityStateSpanAsync_KeepsTheStoredKeyAndSource_SoAResyncUpdatesIt(
        string? editedOriginalId, string editedSource)
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        var edited = ConnectorSpan();
        edited.State = "Cycling";
        edited.OriginalId = editedOriginalId;
        edited.Source = editedSource;
        var updated = await _repository.UpdateActivityStateSpanAsync("glooko-exercise-1", edited, WriteOrigin.Live);

        updated.Should().NotBeNull();
        updated!.OriginalId.Should().Be("glooko-exercise-1");
        updated.Source.Should().Be("glooko-connector");
        updated.State.Should().Be("Cycling");

        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().Where(s => s.DeletedAt == null).ToListAsync())
            .Should().ContainSingle("the resync updates the edited row rather than inserting a second span")
            .Which.State.Should().Be("Running");
    }

    [Fact]
    public async Task UpdateStateSpanAsync_TakesTheEditedKey_AndKeepsTheStoredSource()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var rowId = (await RowsForAsync("glooko-exercise-1")).Single().Id;

        var edited = ConnectorSpan();
        edited.OriginalId = "edited-key";
        edited.Source = "nightscout";
        var updated = await _repository.UpdateStateSpanAsync(rowId.ToString(), edited, WriteOrigin.Live);

        updated!.OriginalId.Should().Be("edited-key");
        updated.Source.Should().Be("glooko-connector");
    }

    [Fact]
    public async Task UpdateActivityStateSpanAsync_ByRowId_KeepsTheStoredKeyAndSource()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var rowId = (await RowsForAsync("glooko-exercise-1")).Single().Id;

        var edited = ConnectorSpan();
        edited.OriginalId = rowId.ToString();
        edited.Source = "nightscout";
        var updated = await _repository.UpdateActivityStateSpanAsync(rowId.ToString(), edited, WriteOrigin.Live);

        updated!.OriginalId.Should().Be("glooko-exercise-1");
        updated.Source.Should().Be("glooko-connector");
    }

    [Fact]
    public async Task SystemSweptSpan_IsRecreatedByTheNextConnectorSync()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var originalRowId = (await RowsForAsync("glooko-exercise-1")).Single().Id;

        _auditContext.IsSystem = true;
        (await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live)).Should().NotBeEmpty();
        _auditContext.IsSystem = false;

        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Exercise))
            .Should().ContainSingle("a system sweep leaves the span re-importable");

        var rows = await RowsForAsync("glooko-exercise-1");
        rows.Should().HaveCount(2, "the swept row stays in place for audit continuity");
        rows.Should().ContainSingle(r => r.Id == originalRowId && r.DeletedAt != null);
        rows.Should().ContainSingle(r => r.Id != originalRowId && r.DeletedAt == null);
    }

    [Fact]
    public async Task DeleteActivityStateSpanAsync_SoftDeletes_AndBlocksRecreation()
    {
        var activity = new StateSpan
        {
            Category = StateSpanCategory.Illness,
            State = "Flu",
            StartTimestamp = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
            Source = "glooko-connector",
            OriginalId = "glooko-illness-1",
        };
        await _repository.UpsertStateSpanAsync(activity, WriteOrigin.Live);
        var originalRowId = (await RowsForAsync("glooko-illness-1")).Single().Id;

        (await _repository.DeleteActivityStateSpanAsync("glooko-illness-1", WriteOrigin.Live)).Should().NotBeEmpty();

        (await _repository.GetActivityStateSpansAsync()).Should().BeEmpty();

        await _repository.UpsertStateSpanAsync(activity, WriteOrigin.Live);

        (await _repository.GetActivityStateSpansAsync()).Should().BeEmpty(
            "a user-deleted activity must not come back on the next sync");
        (await RowsForAsync("glooko-illness-1"))
            .Should().ContainSingle().Which.Id.Should().Be(originalRowId);
    }

    private static StateSpan TreatmentExercise() => new()
    {
        Category = StateSpanCategory.Exercise,
        State = "exercise",
        StartTimestamp = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
        EndTimestamp = new DateTime(2026, 3, 2, 8, 45, 0, DateTimeKind.Utc),
        Source = "nocturne",
        OriginalId = "treatment-exercise-1",
        Metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
        },
    };

    [Fact]
    public async Task AnExerciseSpanWrittenFromATreatmentIsNotAnActivity()
    {
        await _repository.UpsertStateSpanAsync(TreatmentExercise(), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        (await _repository.GetActivityStateSpansAsync()).Should().ContainSingle()
            .Which.OriginalId.Should().Be("glooko-exercise-1");
        (await _repository.GetActivityStateSpanByIdAsync("treatment-exercise-1")).Should().BeNull();
        (await _repository.GetActivityStateSpanByIdAsync("glooko-exercise-1")).Should().NotBeNull();
    }

    [Fact]
    public async Task AnActivityEditByTheIdOfATreatmentExerciseReachesNothing()
    {
        await _repository.UpsertStateSpanAsync(TreatmentExercise(), WriteOrigin.Live);
        var edited = TreatmentExercise();
        edited.State = "Cycling";
        edited.Metadata = new Dictionary<string, object>();

        (await _repository.UpdateActivityStateSpanAsync("treatment-exercise-1", edited, WriteOrigin.Live)).Should().BeNull();

        var row = (await RowsForAsync("treatment-exercise-1")).Single();
        row.State.Should().Be("exercise");
        row.MetadataJson.Should().Contain(StateSpanMetadataExtensions.TreatmentsCollection);
    }

    [Fact]
    public async Task AnActivityDeleteByTheIdOfATreatmentExerciseReachesNothing()
    {
        await _repository.UpsertStateSpanAsync(TreatmentExercise(), WriteOrigin.Live);

        (await _repository.DeleteActivityStateSpanAsync("treatment-exercise-1", WriteOrigin.Live)).Should().BeEmpty();

        (await RowsForAsync("treatment-exercise-1")).Single().DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_OpenSpanInsertedBehindALaterSpan_EndsAtTheLaterStart()
    {
        var laterStart = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = laterStart,
            Source = "loop://iPhone",
            OriginalId = "later",
        }, WriteOrigin.Live);

        await _repository.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = new DateTime(2025, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            Source = "nightscout",
            OriginalId = "backfilled",
        }, WriteOrigin.Live);

        var spans = (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override)).ToList();
        spans.Single(s => s.OriginalId == "backfilled").EndTimestamp.Should().Be(laterStart);
        spans.Single(s => s.OriginalId == "later").IsActive.Should().BeTrue();
    }

    private static StateSpan LoopOverride(string originalId, DateTime start, string source, Dictionary<string, object> metadata) => new()
    {
        Category = StateSpanCategory.Override,
        State = OverrideState.Custom.ToString(),
        StartTimestamp = start,
        Source = source,
        OriginalId = originalId,
        Metadata = metadata,
    };

    private static Dictionary<string, object> TreatmentMetadata(string reason, double factor, string enteredBy = "Loop") =>
        new()
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
            ["reason"] = reason,
            ["insulinNeedsScaleFactor"] = factor,
            ["enteredBy"] = enteredBy,
        };

    private static Dictionary<string, object> DeviceStatusMetadata(string name, double multiplier) =>
        new()
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.DeviceStatusCollection,
            ["name"] = name,
            ["multiplier"] = multiplier,
            ["currentCorrectionRange.minValue"] = 100,
        };

    [Fact]
    public async Task UpsertStateSpanAsync_AStoredTreatmentWithoutACollection_IsSupersededByItsSnapshot()
    {
        var snapshotStart = new DateTime(2026, 1, 3, 8, 0, 0, DateTimeKind.Utc);
        var unmarked = TreatmentMetadata("N Night", 0.9);
        unmarked.Remove(StateSpanMetadataExtensions.CollectionKey);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "treatment", new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc), "Loop", unmarked), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "snapshot", snapshotStart, "loop://iPhone", DeviceStatusMetadata("Night", 0.9)), WriteOrigin.Live);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override))
            .Single(s => s.OriginalId == "treatment").EndTimestamp.Should().Be(snapshotStart);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertStateSpanAsync_TheSameOverrideAsTreatmentAndSnapshot_SupersedesNeither(bool treatmentFirst)
    {
        var treatment = LoopOverride(
            "treatment", new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc), "Loop", TreatmentMetadata("N Night", 0.9));
        var snapshot = LoopOverride(
            "snapshot", new DateTime(2026, 1, 3, 8, 0, 0, DateTimeKind.Utc), "loop://iPhone", DeviceStatusMetadata("Night", 0.9));

        foreach (var span in treatmentFirst ? new[] { treatment, snapshot } : [snapshot, treatment])
            await _repository.UpsertStateSpanAsync(span, WriteOrigin.Live);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override))
            .Should().HaveCount(2).And.OnlyContain(s => s.IsActive);
    }

    [Fact]
    public async Task UpsertStateSpanAsync_TheSamePresetFromTheSameSource_SupersedesTheOpenOne()
    {
        var laterStart = new DateTime(2026, 1, 3, 8, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "first", new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc), "Loop", TreatmentMetadata("N Night", 0.9)), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "second", laterStart, "Loop", TreatmentMetadata("N Night", 0.9)), WriteOrigin.Live);

        var spans = (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override)).ToList();
        spans.Single(s => s.OriginalId == "first").EndTimestamp.Should().Be(laterStart);
        spans.Single(s => s.OriginalId == "second").IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_TheSamePresetFromARemoteThenALocalTreatment_SupersedesTheOpenOne()
    {
        var localStart = new DateTime(2026, 1, 1, 5, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "remote", new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc), "Loop (via remote command)",
            TreatmentMetadata("R Running", 0.8, enteredBy: "Loop (via remote command)")), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "local", localStart, "Loop", TreatmentMetadata("R Running", 0.8)), WriteOrigin.Live);

        var spans = (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override)).ToList();
        spans.Single(s => s.OriginalId == "remote").EndTimestamp.Should().Be(localStart);
        spans.Single(s => s.OriginalId == "local").IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_ADifferentOverrideFromAnotherSource_SupersedesTheOpenOne()
    {
        var laterStart = new DateTime(2026, 1, 3, 8, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "treatment", new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc), "Loop", TreatmentMetadata("P Party", 0.9)), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "snapshot", laterStart, "loop://iPhone", DeviceStatusMetadata("Night", 0.9)), WriteOrigin.Live);

        var spans = (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override)).ToList();
        spans.Single(s => s.OriginalId == "treatment").EndTimestamp.Should().Be(laterStart);
        spans.Single(s => s.OriginalId == "snapshot").IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_OpenSpanBehindTheSameOverride_EndsAtTheFirstDifferentOne()
    {
        var sameStart = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
        var differentStart = new DateTime(2026, 1, 3, 8, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "different", differentStart, "Loop", TreatmentMetadata("X Exercise", 0.5)), WriteOrigin.Live);
        var same = LoopOverride("same", sameStart, "loop://iPhone", DeviceStatusMetadata("Night", 0.9));
        same.EndTimestamp = differentStart;
        await _repository.UpsertStateSpanAsync(same, WriteOrigin.Live);

        await _repository.UpsertStateSpanAsync(LoopOverride(
            "backfilled", new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc), "Loop", TreatmentMetadata("N Night", 0.9)), WriteOrigin.Live);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override))
            .Single(s => s.OriginalId == "backfilled").EndTimestamp.Should().Be(differentStart);
    }

    [Fact]
    public async Task DeletedSpan_IsHiddenFromReadsAndCounts()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);

        (await _repository.GetStateSpanByIdAsync("glooko-exercise-1")).Should().BeNull();
        (await _repository.CountStateSpansAsync(category: StateSpanCategory.Exercise)).Should().Be(0);
        (await _repository.GetActiveAtAsync(
            StateSpanCategory.Exercise, state: null,
            at: new DateTime(2026, 3, 1, 9, 30, 0, DateTimeKind.Utc))).Should().BeNull();
        (await _repository.GetByCategories([StateSpanCategory.Exercise]))[StateSpanCategory.Exercise]
            .Should().BeEmpty();
    }

    [Fact]
    public async Task DeletedSpan_DoesNotBlockASecondDelete_ButReportsNotFound()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        (await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live)).Should().NotBeEmpty();

        (await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live)).Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveAtAsync_respects_tenant_isolation()
    {
        _context.StateSpans.Add(SpanEntity(
            OtherTenantId, StateSpanCategory.Override, "Custom",
            new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc),
            end: null));
        await _context.SaveChangesAsync();

        var result = await _repository.GetActiveAtAsync(
            StateSpanCategory.Override,
            state: null,
            at: new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().BeNull();
    }

    // --- Bulk upsert ---

    private static readonly DateTime BatchDay = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    private static StateSpan Span(
        StateSpanCategory category, string state, int startHour, string originalId, int? endHour = null) => new()
        {
            Category = category,
            State = state,
            StartTimestamp = BatchDay.AddHours(startHour),
            EndTimestamp = endHour is { } end ? BatchDay.AddHours(end) : null,
            Source = "connector",
            OriginalId = originalId,
        };

    private Task<Dictionary<string, StateSpanEntity>> LiveRowsAsync() =>
        _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);

    private Task<IReadOnlyList<string>> RewriteAsync(IReadOnlyList<StateSpan> spans) =>
        _repository.RewriteFromUpstreamAsync("connector", spans, WriteOrigin.Live);

    // --- Rewrite from upstream ---

    [Fact]
    public async Task RewriteFromUpstreamAsync_AShortenedSpanNothingEnded_TakesItsNewEnd()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 12),
            Span(StateSpanCategory.Override, "Custom", 14, "ov-b"),
        ], WriteOrigin.Live);
        var after = (await LiveRowsAsync())["ov-b"];

        var written = await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 10)]);

        written.Should().Equal("ov-a");
        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["ov-a"].SupersededById.Should().BeNull();
        rows["ov-b"].UpdatedAt.Should().Be(after.UpdatedAt, "a span the rewrite does not move is not written");
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanShortenedBeforeTheSpanThatEndedIt_TakesItsOwnEnd()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 9)]);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(9));
        rows["ov-a"].SupersededById.Should().BeNull("an uploaded end is the span's own, which a later delete of ov-b must not move");
        rows["ov-b"].EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(11)]
    [InlineData(null)]
    public async Task RewriteFromUpstreamAsync_ASpanWhoseEndLiesAfterTheSpanThatEndedIt_StaysEndedThere(int? endHour)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);
        var ended = (await LiveRowsAsync())["ov-b"].Id;

        await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour)]);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["ov-a"].SupersededById.Should().Be(ended);
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanMadeOpenBehindALaterSpan_EndsAtIt()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.TemporaryTarget, "Active", 8, "tt-a", endHour: 9),
            Span(StateSpanCategory.TemporaryTarget, "Active", 10, "tt-b"),
        ], WriteOrigin.Live);

        await RewriteAsync([Span(StateSpanCategory.TemporaryTarget, "Active", 8, "tt-a")]);

        var rows = await LiveRowsAsync();
        rows["tt-a"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["tt-a"].SupersededById.Should().Be(rows["tt-b"].Id);
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanThatMovesItsStart_ReSettlesTheSpanItEnded()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 12, "ov-c"), WriteOrigin.Live);

        await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 11, "ov-b")]);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(11));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-b"].Id);
        rows["ov-b"].StartTimestamp.Should().Be(BatchDay.AddHours(11));
        rows["ov-b"].EndTimestamp.Should().Be(BatchDay.AddHours(12), "it still ends where ov-c starts");
        rows["ov-b"].SupersededById.Should().Be(rows["ov-c"].Id);
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanNoLiveRowHolds_WritesNothing()
    {
        await _repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 9)], WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("ov-a", WriteOrigin.Live);

        var written = await RewriteAsync(
            [Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 10), Span(StateSpanCategory.Override, "Custom", 8, "ov-none")]);

        written.Should().BeEmpty();
        (await LiveRowsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(9, 11)]
    [InlineData(7, 9)]
    public async Task RewriteFromUpstreamAsync_TwoNeighboursWhoseStartsBothMove_EndTheEarlierAtTheLatersNewStart(
        int earlierStart, int laterStart)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await RewriteAsync(
        [
            Span(StateSpanCategory.Override, "Custom", earlierStart, "ov-a"),
            Span(StateSpanCategory.Override, "Custom", laterStart, "ov-b"),
        ]);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(laterStart));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-b"].Id);
        rows["ov-b"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanWhoseCategoryChanges_ReleasesTheSpanItEnded()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await RewriteAsync([Span(StateSpanCategory.TemporaryTarget, "Active", 10, "ov-b")]);

        var rows = await LiveRowsAsync();
        rows["ov-b"].Category.Should().Be(nameof(StateSpanCategory.TemporaryTarget));
        rows["ov-a"].EndTimestamp.Should().BeNull("no override follows it any more");
        rows["ov-a"].SupersededById.Should().BeNull();
    }

    [Theory]
    [InlineData("PUT /api/v4/state-spans/ov-b", nameof(StateSpanCategory.Exercise), true)]
    [InlineData("POST /api/v1/treatments", nameof(StateSpanCategory.TemporaryTarget), false)]
    public async Task RewriteFromUpstreamAsync_KeepsOnlyTheCategoryAPersonGaveTheSpan(
        string endpoint, string category, bool keepsMetadata)
    {
        await SeedOverrideChainAsync();
        _auditContext.Endpoint = endpoint;
        var moved = Span(StateSpanCategory.Exercise, "Run", 10, "ov-b", endHour: 12);
        moved.Metadata = new Dictionary<string, object> { ["note"] = "theirs" };
        await _repository.UpdateStateSpanAsync("ov-b", moved, WriteOrigin.Live);
        var sent = Span(StateSpanCategory.TemporaryTarget, "Active", 11, "ov-b", endHour: 13);
        sent.Metadata = new Dictionary<string, object> { ["note"] = "upstream" };

        await RewriteAsync([sent]);

        var row = (await LiveRowsAsync())["ov-b"];
        (row.Category, row.State, row.StartTimestamp, row.EndTimestamp)
            .Should().Be((category, "Active", BatchDay.AddHours(11), (DateTime?)BatchDay.AddHours(13)));
        row.MetadataJson.Should().Contain(keepsMetadata ? "theirs" : "upstream");
    }

    /// <summary>An edit made upstream of a treatment write-back sent is decomposed again, and written by the upsert.</summary>
    [Theory]
    [InlineData("PUT /api/v4/state-spans/ov-b", nameof(StateSpanCategory.Exercise), "theirs")]
    [InlineData("POST /api/v1/treatments", nameof(StateSpanCategory.TemporaryTarget), "upstream")]
    public async Task ANightscoutPull_KeepsOnlyTheCategoryAPersonGaveTheSpan_AndStillClaimsIt(
        string endpoint, string category, string metadata)
    {
        var stored = Span(StateSpanCategory.Override, "Custom", 10, "ov-b");
        stored.Source = null;
        await _repository.UpsertStateSpanAsync(stored, WriteOrigin.Backfill);
        _auditContext.Endpoint = endpoint;
        var moved = Span(StateSpanCategory.Exercise, "Run", 10, "ov-b", endHour: 12);
        moved.Metadata = new Dictionary<string, object> { ["note"] = "theirs" };
        await _repository.UpdateStateSpanAsync("ov-b", moved, WriteOrigin.Backfill);
        var sent = Span(StateSpanCategory.TemporaryTarget, "Active", 11, "ov-b", endHour: 13);
        sent.Metadata = new Dictionary<string, object> { ["note"] = "upstream" };

        using (NightscoutPull.Begin())
            await _repository.BulkUpsertAsync([sent], WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-b"];
        (row.Category, row.State, row.StartTimestamp, row.EndTimestamp, row.Source)
            .Should().Be((category, "Active", BatchDay.AddHours(11), (DateTime?)BatchDay.AddHours(13), sent.Source));
        row.MetadataJson.Should().Contain(metadata);
    }

    [Fact]
    public async Task ADeleteOfASourcesActivities_AnnouncesTheMotionSpanItOpened()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Motion, "walking", 8, "mo-a"),
            Span(StateSpanCategory.Motion, "driving", 10, "mo-b"),
        ], WriteOrigin.Live);
        (await LiveRowsAsync())["mo-a"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        var changes = new RecordingRecordChanges();

        await new DecomposedActivityKeys(_context.AsFactory(), TimeProvider.System, changes)
            .DeleteFromSourceAsync("connector", new HashSet<string> { "mo-b" });

        changes.Batches.Should().HaveCount(2);
        await AssertReopenedAsync(changes.Batches[1], "mo-a", end: null);
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanAPersonOnlyRenamed_FollowsTheUpstreamType()
    {
        await SeedOverrideChainAsync();
        _auditContext.Endpoint = "PUT /api/v4/state-spans/ov-b";
        await _repository.UpdateStateSpanAsync(
            "ov-b", Span(StateSpanCategory.Override, "Eating", 10, "ov-b", endHour: 12), WriteOrigin.Live);

        await RewriteAsync([Span(StateSpanCategory.TemporaryTarget, "Active", 10, "ov-b", endHour: 12)]);

        (await LiveRowsAsync())["ov-b"].Category.Should().Be(nameof(StateSpanCategory.TemporaryTarget));
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanAnotherSourceStores_IsNotWritten()
    {
        var theirs = Span(StateSpanCategory.Override, "Custom", 8, "ov-a");
        theirs.Source = "uploader";
        await _repository.UpsertStateSpanAsync(theirs, WriteOrigin.Live);
        var before = (await LiveRowsAsync())["ov-a"];

        var written = await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 9)]);

        written.Should().BeEmpty();
        var row = (await LiveRowsAsync())["ov-a"];
        row.EndTimestamp.Should().BeNull();
        row.UpdatedAt.Should().Be(before.UpdatedAt);
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_AStartMovedEarlierPastASpan_EndsAtThatSpan()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 7, "ov-b")]);

        var rows = await LiveRowsAsync();
        rows["ov-b"].EndTimestamp.Should().Be(BatchDay.AddHours(8));
        rows["ov-b"].SupersededById.Should().Be(rows["ov-a"].Id);
        rows["ov-a"].EndTimestamp.Should().BeNull("the span that ended it now starts before it");
        rows["ov-a"].SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_AStartMovedLaterPastTheSpanThatEndedIt_EndsThatSpanInstead()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 11, "ov-a")]);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().BeNull();
        rows["ov-a"].SupersededById.Should().BeNull();
        rows["ov-b"].EndTimestamp.Should().Be(BatchDay.AddHours(11));
        rows["ov-b"].SupersededById.Should().Be(rows["ov-a"].Id);
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_ASpanWhoseSupersederIsDeleted_EndsAtItsFirstLiveSuccessor()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 12, "ov-c"), WriteOrigin.Live);
        var deleted = (await LiveRowsAsync())["ov-b"].Id;
        await _repository.DeleteStateSpanAsync("ov-b", WriteOrigin.Live);
        await _context.StateSpans.Where(s => s.LegacyId == "ov-a").ExecuteUpdateAsync(u => u
            .SetProperty(s => s.EndTimestamp, BatchDay.AddHours(10))
            .SetProperty(s => s.SupersededById, deleted));

        await RewriteAsync([Span(StateSpanCategory.Override, "Custom", 8, "ov-a")]);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(12));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-c"].Id);
    }

    // --- An uploaded end against a superseded end ---

    /// <summary>A crawl writes an upload by the upsert, a reconcile by the rewrite; both must leave one row.</summary>
    private async Task UploadAsync(bool republish, params StateSpan[] spans)
    {
        if (republish)
            await RewriteAsync(spans);
        else
            await _repository.BulkUpsertAsync(spans, WriteOrigin.Live);
    }

    [Theory]
    [InlineData(false, 11)]
    [InlineData(true, 11)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task AnUploadedEndPastTheSpanThatEndedIt_KeepsTheEndThatSpanGave_ByEitherWriter(bool republish, int? endHour)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);
        var ended = (await LiveRowsAsync())["ov-b"].Id;

        await UploadAsync(republish, Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour));

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(10), "an upload does not stretch a span over the span that ended it");
        rows["ov-a"].SupersededById.Should().Be(ended);
        rows["ov-b"].EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    [InlineData(false, 10)]
    [InlineData(true, 10)]
    public async Task AnUploadedEndAtOrBeforeTheSpanThatEndedIt_IsTheUploadsOwn_ByEitherWriter(bool republish, int endHour)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await UploadAsync(republish, Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour));

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(endHour));
        rows["ov-a"].SupersededById.Should().BeNull("an uploaded end is the span's own, which a later delete of ov-b must not move");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadPastTheSpanThatEndedIt_WhenThatSpanMoves_EndsAtItsNewStart_ByEitherWriter(bool republish)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await UploadAsync(republish,
            Span(StateSpanCategory.Override, "Custom", 12, "ov-b"),
            Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 13));

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(12));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-b"].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadThatLeavesASpanAlone_WhenTheSpanThatEndedItMoves_EndsItAtItsNewStart_ByEitherWriter(bool republish)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await UploadAsync(republish,
            Span(StateSpanCategory.Override, "Custom", 8, "ov-a"),
            Span(StateSpanCategory.Override, "Custom", 12, "ov-b"));

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(12));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-b"].Id);
    }

    /// <summary>
    /// D [6,8) ended by A, a span of another preset, and A [8,10) ended by B. The upload moves A to 5 with no
    /// end, so D runs on to B, and A now ends where D starts.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadThatMovesASpansStartBeforeTheSpanItEnded_ReleasesThatSpan_ByEitherWriter(bool republish)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 6, "ov-d"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Eating", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);
        var before = await LiveRowsAsync();
        before["ov-d"].SupersededById.Should().Be(before["ov-a"].Id);
        before["ov-a"].SupersededById.Should().Be(before["ov-b"].Id);

        await UploadAsync(republish, Span(StateSpanCategory.Override, "Eating", 5, "ov-a"));

        var rows = await LiveRowsAsync();
        (rows["ov-d"].StartTimestamp, rows["ov-d"].EndTimestamp, rows["ov-d"].SupersededById)
            .Should().Be((BatchDay.AddHours(6), BatchDay.AddHours(10), rows["ov-b"].Id));
        (rows["ov-a"].StartTimestamp, rows["ov-a"].EndTimestamp, rows["ov-a"].SupersededById)
            .Should().Be((BatchDay.AddHours(5), BatchDay.AddHours(6), rows["ov-d"].Id));
        (rows["ov-b"].EndTimestamp, rows["ov-b"].SupersededById).Should().Be((null, null));
    }

    /// <summary>
    /// ov-r ends at 8 by its own end but still names ov-m, which starts at 10. Moving ov-m clears that
    /// pointer, which is also what the re-sent ov-r leaves, so the save writes nothing more to ov-r.
    /// </summary>
    [Fact]
    public async Task BulkUpsertAsync_ARowTheReleaseAlreadyLeftAsSent_IsAnsweredWithItsStoredStamp()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-m"), WriteOrigin.Live);
        var stalePointer = SpanEntity(
            _context.TenantId, StateSpanCategory.Override, "Eating", BatchDay.AddHours(6), BatchDay.AddHours(8));
        stalePointer.LegacyId = "ov-r";
        stalePointer.Source = "connector";
        stalePointer.SupersededById = (await LiveRowsAsync())["ov-m"].Id;
        _context.StateSpans.Add(stalePointer);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var answered = await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 12, "ov-m"),
            Span(StateSpanCategory.Override, "Eating", 6, "ov-r", endHour: 8),
        ], WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-r"];
        (row.EndTimestamp, row.SupersededById).Should().Be((BatchDay.AddHours(8), null));
        var span = answered.Single(a => a.Span.OriginalId == "ov-r").Span;
        (span.EndTimestamp, span.SupersededById, span.UpdatedAt)
            .Should().Be((row.EndTimestamp, null, row.UpdatedAt), "the answer is the row as stored");
    }

    [Fact]
    public async Task BulkUpsertAsync_ThatMovesASpansStart_AnswersItAsStored()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 6, "ov-d"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Eating", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        var answered = (await _repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Eating", 5, "ov-a")], WriteOrigin.Live))
            .Should().ContainSingle().Subject;

        var rows = await LiveRowsAsync();
        answered.Outcome.Should().Be(UpsertOutcome.Updated);
        answered.Span.EndTimestamp.Should().Be(BatchDay.AddHours(6));
        answered.Span.SupersededById.Should().Be(rows["ov-d"].Id.ToString());
    }

    /// <summary>A ended by C at 12, then B [10,11) arrives between them, as a backfill with its own end.</summary>
    [Fact]
    public async Task BulkUpsertAsync_AnEndedSpanBetweenASpanAndItsSuperseder_EndsThatSpanAtIt()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 12, "ov-c"), WriteOrigin.Live);

        var answered = await _repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Eating", 10, "ov-b", endHour: 11)], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-b"].Id);
        (rows["ov-b"].EndTimestamp, rows["ov-b"].SupersededById).Should().Be((BatchDay.AddHours(11), null));
        rows["ov-c"].EndTimestamp.Should().BeNull();
        answered.Should().ContainSingle().Which.Span.EndTimestamp.Should().Be(BatchDay.AddHours(11));
    }

    [Fact]
    public async Task BulkUpsertAsync_AnEndedSpanInsideASpanWithAnUploadedEnd_LeavesThatEnd()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 11),
            Span(StateSpanCategory.Override, "Custom", 12, "ov-c"),
        ], WriteOrigin.Live);
        var before = (await LiveRowsAsync())["ov-a"];

        await _repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Eating", 9, "ov-b", endHour: 10)], WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-a"];
        (row.EndTimestamp, row.SupersededById, row.UpdatedAt)
            .Should().Be((BatchDay.AddHours(11), null, before.UpdatedAt), "an uploaded end is the span's own");
    }

    [Fact]
    public async Task UpdateStateSpansAsync_AFoldThatEndsASupersededSpanLater_KeepsTheEndItsSupersederGave()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);
        var ended = (await LiveRowsAsync())["ov-b"].Id;
        var extended = Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 11);
        extended.Id = "ov-a";

        await _repository.UpdateStateSpansAsync([extended], WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-a"];
        row.EndTimestamp.Should().Be(BatchDay.AddHours(10));
        row.SupersededById.Should().Be(ended);
    }

    [Fact]
    public async Task UpdateStateSpansAsync_AFoldThatLeavesASupersededEndAlone_KeepsItsSuperseder()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);
        var ended = (await LiveRowsAsync())["ov-b"].Id;
        var moved = Span(StateSpanCategory.Override, "Custom", 9, "ov-a", endHour: 10);
        moved.Id = "ov-a";

        await _repository.UpdateStateSpansAsync([moved], WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-a"];
        row.StartTimestamp.Should().Be(BatchDay.AddHours(9));
        row.EndTimestamp.Should().Be(BatchDay.AddHours(10));
        row.SupersededById.Should().Be(ended, "the fold handed back the end it read, which a delete of ov-b must still reopen");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateStateSpansAsync_AFoldThatMovesTheSpanThatEndedAnOpenedSpan_EndsItAtTheNewStart(bool supersederFirst)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.TemporaryTarget, "Custom", 8, "tt-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.TemporaryTarget, "Custom", 10, "tt-b"), WriteOrigin.Live);
        var opened = Span(StateSpanCategory.TemporaryTarget, "Custom", 8, "tt-a");
        opened.Id = "tt-a";
        var moved = Span(StateSpanCategory.TemporaryTarget, "Custom", 11, "tt-b");
        moved.Id = "tt-b";

        var folded = await _repository.UpdateStateSpansAsync(supersederFirst ? [moved, opened] : [opened, moved], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["tt-a"].EndTimestamp.Should().Be(BatchDay.AddHours(11), "the fold saves tt-b at 11 before tt-a is ended");
        rows["tt-a"].SupersededById.Should().Be(rows["tt-b"].Id);
        folded.Single(s => s!.OriginalId == "tt-a")!.EndTimestamp.Should().Be(BatchDay.AddHours(11));
    }

    [Fact]
    public async Task UpdateStateSpansAsync_AFoldThatAlsoMovesTheOpenedSpansStart_DoesNotEndItAtItself()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.TemporaryTarget, "Custom", 8, "tt-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.TemporaryTarget, "Custom", 10, "tt-b"), WriteOrigin.Live);
        var moved = Span(StateSpanCategory.TemporaryTarget, "Custom", 11, "tt-b");
        moved.Id = "tt-b";
        var opened = Span(StateSpanCategory.TemporaryTarget, "Custom", 7, "tt-a");
        opened.Id = "tt-a";

        await _repository.UpdateStateSpansAsync([moved, opened], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["tt-a"].StartTimestamp.Should().Be(BatchDay.AddHours(7));
        rows["tt-a"].EndTimestamp.Should().Be(BatchDay.AddHours(11));
        rows["tt-a"].SupersededById.Should().Be(rows["tt-b"].Id, "the stored tt-a at 8 is the span itself, not its successor");
    }

    /// <summary>Every span of a chain moves by one hour, in as many statements for forty spans as for four.</summary>
    [Fact]
    public async Task UpdateStateSpansAsync_ARedatedChain_SettlesInAsManyStatementsForFortyAsForFour()
    {
        var four = await RedateChainAsync(StateSpanCategory.TemporaryTarget, "short", 4);
        var forty = await RedateChainAsync(StateSpanCategory.Motion, "long", 40);

        forty.Should().Be(four);
        var rows = await LiveRowsAsync();
        for (var i = 0; i < 39; i++)
            rows[$"long-{i}"].EndTimestamp.Should().Be(BatchDay.AddHours(2 + i));
        rows["long-39"].EndTimestamp.Should().BeNull();
    }

    private async Task<(int Selects, int Updates)> RedateChainAsync(StateSpanCategory category, string key, int spans)
    {
        await _repository.BulkUpsertAsync(
            [.. Enumerable.Range(0, spans).Select(i => Span(category, "Custom", i, $"{key}-{i}"))],
            WriteOrigin.Live);
        var redated = Enumerable.Range(0, spans).Select(i =>
        {
            var span = Span(category, "Custom", i + 1, $"{key}-{i}");
            span.Id = span.OriginalId;
            return span;
        }).ToList();

        _statements.Reset();
        await _repository.UpdateStateSpansAsync(redated, WriteOrigin.Live);
        return (_statements.Selects, _statements.Updates);
    }

    [Fact]
    public async Task UpdateStateSpanAsync_AnEditedEndPastTheSpanThatEndedIt_IsTheEditors()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await _repository.UpdateStateSpanAsync("ov-a", Span(StateSpanCategory.Override, "Custom", 8, "ov-a", endHour: 11), WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-a"];
        row.EndTimestamp.Should().Be(BatchDay.AddHours(11), "a user's edit wins over supersession");
        row.SupersededById.Should().BeNull();
    }

    /// <summary>
    /// Settling the batch reads the store and writes the ends it moves in as many statements for fifty
    /// spans, each ended at the next, as for one.
    /// </summary>
    [Fact]
    public async Task BulkUpsertAsync_OpenSpansBehindAStoredSuccessor_RunAsManyStatementsForFiftyAsForOne()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.TemporaryTarget, "Custom", 200, "tt-stored"), WriteOrigin.Live);

        _statements.Reset();
        await _repository.BulkUpsertAsync(
            [.. Enumerable.Range(0, 50).Select(i => Span(StateSpanCategory.TemporaryTarget, "Custom", 100 + i, $"tt-{i}"))], WriteOrigin.Live);
        var fifty = (_statements.Selects, _statements.Updates);

        _statements.Reset();
        await _repository.BulkUpsertAsync([Span(StateSpanCategory.TemporaryTarget, "Custom", 1, "tt-one")], WriteOrigin.Live);
        var one = (_statements.Selects, _statements.Updates);

        fifty.Should().Be(one);
        one.Updates.Should().Be(1);
        var rows = await LiveRowsAsync();
        rows["tt-0"].EndTimestamp.Should().Be(BatchDay.AddHours(101));
        rows["tt-49"].EndTimestamp.Should().Be(BatchDay.AddHours(200), "the last span ends at the stored successor");
        rows["tt-one"].EndTimestamp.Should().Be(BatchDay.AddHours(100));
    }

    /// <summary>
    /// A span of a category nothing supersedes releases nothing when its start moves, so the batch runs
    /// what one that only changes an end runs.
    /// </summary>
    [Fact]
    public async Task BulkUpsertAsync_ANonExclusiveSpanWhoseStartMoves_RunsNoSettle()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Exercise, "Running", 8, "ex-moved", endHour: 9),
            Span(StateSpanCategory.Exercise, "Running", 10, "ex-ended", endHour: 11),
        ], WriteOrigin.Live);

        _statements.Reset();
        await _repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 7, "ex-moved", endHour: 9)], WriteOrigin.Live);
        var moved = (_statements.Selects, _statements.Updates, _statements.Transactions);

        _statements.Reset();
        await _repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 10, "ex-ended", endHour: 12)], WriteOrigin.Live);
        var ended = (_statements.Selects, _statements.Updates, _statements.Transactions);

        moved.Should().Be(ended);
        (await LiveRowsAsync())["ex-moved"].StartTimestamp.Should().Be(BatchDay.AddHours(7));
    }

    /// <summary>
    /// A span under a long later history reads only the nearest stored spans as successor candidates,
    /// not the whole history after it.
    /// </summary>
    [Fact]
    public async Task LoadCandidatesAsync_UnderALongLaterHistory_ReadsOnlyTheNearestSpans()
    {
        await _repository.BulkUpsertAsync(
            [.. Enumerable.Range(0, 60).Select(i =>
                Span(StateSpanCategory.TemporaryTarget, "Custom", 300 + i, $"tt-history-{i}", endHour: 301 + i))], WriteOrigin.Live);
        var key = StateSpanSuccession.Key(nameof(StateSpanCategory.TemporaryTarget), "Custom", BatchDay.AddHours(1));

        var candidates = await StateSpanSuccession.LoadCandidatesAsync(_context, [key], CancellationToken.None);

        candidates[key].Select(s => s.LegacyId).Should().Equal(
            Enumerable.Range(0, StateSpanSuccession.Candidates).Select(i => $"tt-history-{i}"));
    }

    /// <summary>
    /// Of <see cref="StateSpanSuccession.Candidates"/> + 1 later spans whose last two start together, the
    /// read keeps the lower id and cuts the higher, whichever was stored first, and the cut span is still
    /// read, so a span that follows is not missed for sharing a start.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstStoredAsync_ASpanSharingTheLastCandidatesStart_IsReadWhicheverIdItHas(bool followerIdIsLater)
    {
        var category = nameof(StateSpanCategory.TemporaryTarget);
        StateSpanEntity Stored(Guid id, int hour, string legacyId) => new()
        {
            Id = id,
            TenantId = TestTenantId,
            Category = category,
            State = "Custom",
            StartTimestamp = BatchDay.AddHours(hour),
            LegacyId = legacyId,
        };
        var passedOver = Enumerable.Range(0, StateSpanSuccession.Candidates - 1)
            .Select(i => Stored(Guid.CreateVersion7(), 300 + i, $"tt-passed-{i}")).ToList();
        var lower = new Guid("00000000-0000-0000-0000-000000000001");
        var higher = new Guid("ffffffff-0000-0000-0000-000000000001");
        var follower = Stored(followerIdIsLater ? higher : lower, 400, "tt-follower");
        var tied = Stored(followerIdIsLater ? lower : higher, 400, "tt-tied");
        var open = Stored(Guid.CreateVersion7(), 1, "tt-open");
        StateSpanEntity[] tiedByStoredOrder = [.. new[] { follower, tied }.OrderByDescending(s => s.Id)];
        _context.StateSpans.AddRange([open, .. passedOver, .. tiedByStoredOrder]);
        await _context.SaveChangesAsync();
        var key = StateSpanSuccession.Key(category, "Custom", open.StartTimestamp);

        var candidates = (await StateSpanSuccession.LoadCandidatesAsync(_context, [key], CancellationToken.None))[key];
        var successor = await StateSpanSuccession.FirstStoredAsync(
            _context, open, null, candidates, s => s.LegacyId == "tt-follower", CancellationToken.None);

        candidates.Should().HaveCount(StateSpanSuccession.Candidates);
        candidates[^1].Id.Should().Be(lower);
        successor.Should().NotBeNull().And.Match<StateSpanEntity>(s => s.LegacyId == "tt-follower");
    }

    /// <summary>
    /// When every candidate read is a copy of the same override, which does not end it, the successor
    /// is the first conflicting span beyond them.
    /// </summary>
    [Fact]
    public async Task BulkUpsertAsync_EveryCandidatePassedOver_EndsAtTheFirstConflictingSpanBeyond()
    {
        StateSpan Override(int hour, string id, string collection, string name, int? endHour) => new()
        {
            Category = StateSpanCategory.Override,
            State = "Custom",
            StartTimestamp = BatchDay.AddHours(hour),
            EndTimestamp = endHour is { } end ? BatchDay.AddHours(end) : null,
            Source = "loop://iPhone",
            OriginalId = id,
            Metadata = new() { [StateSpanMetadataExtensions.CollectionKey] = collection, ["name"] = name },
        };
        await _repository.BulkUpsertAsync(
        [
            .. Enumerable.Range(0, StateSpanSuccession.Candidates + 2)
                .Select(i => Override(300 + i, $"ov-same-{i}", StateSpanMetadataExtensions.DeviceStatusCollection, "Run", 301 + i)),
            Override(400, "ov-other", StateSpanMetadataExtensions.DeviceStatusCollection, "Sleep", 401),
        ], WriteOrigin.Live);

        await _repository.BulkUpsertAsync([Override(1, "ov-treatment", StateSpanMetadataExtensions.TreatmentsCollection, "Run", null)], WriteOrigin.Live);

        (await LiveRowsAsync())["ov-treatment"].EndTimestamp.Should().Be(BatchDay.AddHours(400));
    }

    [Fact]
    public async Task BulkUpsertAsync_ANewSpan_IsCreated()
    {
        var written = await _repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 8, "ex-new", endHour: 9)], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Outcome.Should().Be(UpsertOutcome.Created);
    }

    [Fact]
    public async Task BulkUpsertAsync_AnIdenticalReupsert_IsUnchanged()
    {
        await _repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 8, "ex-same", endHour: 9)], WriteOrigin.Live);

        var written = await _repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 8, "ex-same", endHour: 9)], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Outcome.Should().Be(UpsertOutcome.Unchanged);
    }

    [Fact]
    public async Task BulkUpsertAsync_AReupsertWithANewEndOrMetadata_IsUpdated()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Exercise, "Running", 8, "ex-end", endHour: 9),
            Span(StateSpanCategory.Exercise, "Running", 10, "ex-metadata", endHour: 11),
        ], WriteOrigin.Live);
        var newMetadata = Span(StateSpanCategory.Exercise, "Running", 10, "ex-metadata", endHour: 11);
        newMetadata.Metadata = new() { ["intensity"] = "high" };

        var written = await _repository.BulkUpsertAsync(
            [Span(StateSpanCategory.Exercise, "Running", 8, "ex-end", endHour: 10), newMetadata], WriteOrigin.Live);

        written.Select(w => w.Outcome).Should().Equal(UpsertOutcome.Updated, UpsertOutcome.Updated);
    }

    [Fact]
    public async Task BulkUpsertAsync_ASpanAUserDeleted_WritesNothing()
    {
        await _repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 8, "ex-deleted", endHour: 9)], WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("ex-deleted", WriteOrigin.Live);

        var written = await _repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 8, "ex-deleted", endHour: 9)], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Outcome.Should().BeNull();
        (await LiveRowsAsync()).Should().NotContainKey("ex-deleted");
    }

    [Fact]
    public async Task BulkUpsertAsync_ExclusiveBatch_EachSpanSupersedesTheOneBeforeIt()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "ov-stored"), WriteOrigin.Live);

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 10, "ov-a"),
            Span(StateSpanCategory.Override, "Eating", 11, "ov-b"),
            Span(StateSpanCategory.Override, "Custom", 12, "ov-c"),
        ], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["ov-stored"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["ov-stored"].SupersededById.Should().Be(rows["ov-a"].Id);
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(11));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-b"].Id);
        rows["ov-b"].EndTimestamp.Should().Be(BatchDay.AddHours(12));
        rows["ov-b"].SupersededById.Should().Be(rows["ov-c"].Id);
        rows["ov-c"].EndTimestamp.Should().BeNull();
        rows["ov-c"].SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task CreateActivitiesAsStateSpansAsync_XDripMotionClass_EachRecordEndsTheOneBeforeIt()
    {
        static StateSpan Motion(string motionClass, long at)
        {
            var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>($$"""
                {"type":"motion-class","timeStamp":{{at}},"created_at":"2026-05-28T20:26:40Z","class":"{{motionClass}}"}
                """)!;
            activity.Mills = at;
            return Nocturne.Infrastructure.Data.Mappers.ActivityStateSpanMapper.ToStateSpan(activity);
        }

        var still = new DateTimeOffset(BatchDay.AddHours(8)).ToUnixTimeMilliseconds();
        var walking = still + 600_000;
        var inVehicle = walking + 600_000;

        await _repository.CreateActivitiesAsStateSpansAsync([Motion("still", still)], WriteOrigin.Live);
        await _repository.CreateActivitiesAsStateSpansAsync(
            [Motion("walking", walking), Motion("in vehicle", inVehicle)], WriteOrigin.Live);

        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.State);
        rows.Values.Should().OnlyContain(s => s.Category == nameof(StateSpanCategory.Motion));
        rows["still"].EndTimestamp.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(walking).UtcDateTime);
        rows["still"].SupersededById.Should().Be(rows["walking"].Id);
        rows["walking"].EndTimestamp.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(inVehicle).UtcDateTime);
        rows["walking"].SupersededById.Should().Be(rows["in vehicle"].Id);
        rows["in vehicle"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task BulkUpsertAsync_OutOfOrderBatch_EndsEachSpanAtTheNextStart()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 3, "pr-stored"), WriteOrigin.Live);

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, "Automatic", 10, "pr-late"),
            Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-early"),
        ], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pr-stored"].EndTimestamp.Should().Be(BatchDay.AddHours(5));
        rows["pr-stored"].SupersededById.Should().Be(rows["pr-early"].Id);
        rows["pr-early"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["pr-early"].SupersededById.Should().Be(rows["pr-late"].Id);
        rows["pr-late"].EndTimestamp.Should().BeNull("a span starting before it cannot supersede it");
    }

    [Fact]
    public async Task UpsertStateSpanAsync_OutOfOrderAcrossCalls_EndsEachSpanAtTheNextStart()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-x"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-b"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 3, "pr-c"), WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pr-x"].EndTimestamp.Should().Be(BatchDay.AddHours(3));
        rows["pr-x"].SupersededById.Should().Be(rows["pr-c"].Id);
        rows["pr-c"].EndTimestamp.Should().Be(BatchDay.AddHours(5));
        rows["pr-c"].SupersededById.Should().Be(rows["pr-b"].Id);
        rows["pr-b"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_BackfillBehindASuccessor_LeavesAnUploadedEndInPlace()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-x"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-b"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-x", endHour: 2), WriteOrigin.Live);
        (await LiveRowsAsync())["pr-x"].SupersededById.Should().BeNull();

        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 3, "pr-c"), WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pr-x"].EndTimestamp.Should().Be(BatchDay.AddHours(2));
        rows["pr-x"].SupersededById.Should().BeNull();
        rows["pr-c"].EndTimestamp.Should().Be(BatchDay.AddHours(5));
    }

    [Fact]
    public async Task UpsertStateSpanAsync_SupersededSpanReUploadedOpen_StaysClosedAtItsSuccessorsStart()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "ov-a"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "ov-b"), WriteOrigin.Live);

        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "ov-a"), WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-b"].Id);
        rows["ov-b"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_BackfillBehindASuccessor_LeavesAnEndItDidNotSet()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-b"), WriteOrigin.Live);
        var successorId = (await LiveRowsAsync())["pr-b"].Id;
        var stalePointer = SpanEntity(
            _context.TenantId, StateSpanCategory.Profile, "Active", BatchDay.AddHours(1), BatchDay.AddHours(2));
        stalePointer.LegacyId = "pr-x";
        stalePointer.SupersededById = successorId;
        _context.StateSpans.Add(stalePointer);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 3, "pr-c"), WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pr-x"].EndTimestamp.Should().Be(BatchDay.AddHours(2));
        rows["pr-x"].SupersededById.Should().Be(successorId);
    }

    [Fact]
    public async Task BulkUpsertAsync_BackfillBehindASuccessor_LeavesAnEndItDidNotSetOnARowInTheBatch()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-b"), WriteOrigin.Live);
        var successorId = (await LiveRowsAsync())["pr-b"].Id;
        var stalePointer = SpanEntity(
            _context.TenantId, StateSpanCategory.Profile, "Active", BatchDay.AddHours(1), BatchDay.AddHours(2));
        stalePointer.LegacyId = "pr-x";
        stalePointer.SupersededById = successorId;
        _context.StateSpans.Add(stalePointer);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-x", endHour: 2),
            Span(StateSpanCategory.PumpMode, "Automatic", 3, "pr-c"),
        ], WriteOrigin.Live);

        (await LiveRowsAsync())["pr-x"].EndTimestamp.Should().Be(BatchDay.AddHours(2));
    }

    [Fact]
    public async Task BulkUpsertAsync_StoredSuccessorMovedByTheBatch_IsReadAtItsNewStart()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-moved"), WriteOrigin.Live);

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, "Automatic", 8, "pr-moved"),
            Span(StateSpanCategory.PumpMode, "Automatic", 3, "pr-backfilled"),
        ], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pr-backfilled"].EndTimestamp.Should().Be(BatchDay.AddHours(8));
        rows["pr-backfilled"].SupersededById.Should().Be(rows["pr-moved"].Id);
    }

    [Fact]
    public async Task BulkUpsertAsync_BackfillBehindASuccessor_LeavesATombstoneItClosed()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-x"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-b"), WriteOrigin.Live);
        (await _repository.DeleteStateSpanAsync("pr-x", WriteOrigin.Live)).Should().NotBeEmpty();

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-x"),
            Span(StateSpanCategory.PumpMode, "Automatic", 3, "pr-c"),
        ], WriteOrigin.Live);

        var tombstone = (await RowsForAsync("pr-x")).Should().ContainSingle().Subject;
        tombstone.DeletedAt.Should().NotBeNull();
        tombstone.EndTimestamp.Should().Be(BatchDay.AddHours(5));
        (await LiveRowsAsync())["pr-c"].EndTimestamp.Should().Be(BatchDay.AddHours(5));
    }

    [Fact]
    public async Task BulkUpsertAsync_BackfillAtTheStartOfAClosedSpan_LeavesThatSpanItsLength()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-x"),
            Span(StateSpanCategory.PumpMode, "Automatic", 5, "pr-b"),
            Span(StateSpanCategory.PumpMode, "Automatic", 1, "pr-c"),
        ], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pr-x"].EndTimestamp.Should().Be(BatchDay.AddHours(5));
        rows["pr-x"].SupersededById.Should().Be(rows["pr-b"].Id);
        rows["pr-c"].EndTimestamp.Should().Be(BatchDay.AddHours(5));
    }

    [Fact]
    public async Task BulkUpsertAsync_TwoOpenSpansAtOneInstant_LeavesBothOpen()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 9, "ov-a"),
            Span(StateSpanCategory.Override, "Custom", 9, "ov-b"),
        ], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().BeNull();
        rows["ov-a"].SupersededById.Should().BeNull();
        rows["ov-b"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task BulkUpsertAsync_PumpModeBatch_SupersedesOnlyTheSameState()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString(), 10, "pm-auto-1"),
            Span(StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), 11, "pm-suspend"),
            Span(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString(), 12, "pm-auto-2"),
        ], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pm-auto-1"].SupersededById.Should().Be(rows["pm-auto-2"].Id);
        rows["pm-auto-1"].EndTimestamp.Should().Be(BatchDay.AddHours(12));
        rows["pm-suspend"].EndTimestamp.Should().BeNull();
        rows["pm-auto-2"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task BulkUpsertAsync_OutOfOrderPumpMode_EndsAtTheNextSameStateStart()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), 11, "pm-suspend"),
            Span(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString(), 12, "pm-auto-late"),
            Span(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString(), 10, "pm-auto-early"),
        ], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["pm-auto-early"].EndTimestamp.Should().Be(BatchDay.AddHours(12));
        rows["pm-auto-early"].SupersededById.Should().Be(rows["pm-auto-late"].Id);
        rows["pm-suspend"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task BulkUpsertAsync_MixedBatch_UpdatesStoredRowsWithoutDuplicating()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "ex-stored"), WriteOrigin.Live);
        var storedId = (await RowsForAsync("ex-stored")).Single().Id;

        var written = await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Exercise, "Running", 8, "ex-stored", endHour: 9),
            Span(StateSpanCategory.Exercise, "Cycling", 10, "ex-new"),
            Span(StateSpanCategory.Exercise, "Cycling", 10, "ex-new", endHour: 11),
        ], WriteOrigin.Live);

        written.Select(w => w.Outcome).Should().Equal(UpsertOutcome.Updated, UpsertOutcome.Created, UpsertOutcome.Created);
        var stored = (await RowsForAsync("ex-stored")).Should().ContainSingle().Subject;
        stored.Id.Should().Be(storedId);
        stored.EndTimestamp.Should().Be(BatchDay.AddHours(9));
        (await RowsForAsync("ex-new")).Should().ContainSingle()
            .Which.EndTimestamp.Should().Be(
                BatchDay.AddHours(11), "a repeated OriginalId updates the row its first occurrence inserted");
    }

    [Fact]
    public async Task BulkUpsertAsync_UserDeletedSpan_IsNotRecreated_WhileTheRestOfTheBatchLands()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var originalRowId = (await RowsForAsync("glooko-exercise-1")).Single().Id;
        (await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live)).Should().NotBeEmpty();

        await _repository.BulkUpsertAsync(
            [ConnectorSpan(), Span(StateSpanCategory.Exercise, "Cycling", 10, "ex-new")], WriteOrigin.Live);

        (await RowsForAsync("glooko-exercise-1")).Should().ContainSingle()
            .Which.Id.Should().Be(originalRowId);
        (await RowsForAsync("ex-new")).Should().ContainSingle();
    }

    [Fact]
    public async Task BulkUpsertAsync_UserDeletedOpenSpan_IsNotSupersededByALaterSpanInTheBatch()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "ov-deleted"), WriteOrigin.Live);
        (await _repository.DeleteStateSpanAsync("ov-deleted", WriteOrigin.Live)).Should().NotBeEmpty();

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 9, "ov-deleted"),
            Span(StateSpanCategory.Override, "Custom", 10, "ov-new"),
        ], WriteOrigin.Live);

        var tombstone = (await RowsForAsync("ov-deleted")).Should().ContainSingle().Subject;
        tombstone.DeletedAt.Should().NotBeNull();
        tombstone.EndTimestamp.Should().BeNull();
        tombstone.SupersededById.Should().BeNull();
        (await RowsForAsync("ov-new")).Should().ContainSingle();
    }

    [Fact]
    public async Task BulkUpsertAsync_LeavesNoStateSpanTracked_EvenForEveryTombstoneItLoaded()
    {
        foreach (var hour in new[] { 8, 9 })
        {
            var tombstone = SpanEntity(
                _context.TenantId, StateSpanCategory.Exercise, "Running", BatchDay.AddHours(hour), null);
            tombstone.LegacyId = "ex-twice-deleted";
            tombstone.DeletedAt = BatchDay.AddHours(hour + 1);
            _context.StateSpans.Add(tombstone);
            _context.Entry(tombstone).Property("DeletedByUser").CurrentValue = true;
        }
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Exercise, "Running", 8, "ex-twice-deleted"),
            Span(StateSpanCategory.Override, "Custom", 10, "ov-new"),
        ], WriteOrigin.Live);

        _context.ChangeTracker.Entries<StateSpanEntity>().Should().BeEmpty();
        (await RowsForAsync("ex-twice-deleted")).Should().HaveCount(2).And.OnlyContain(r => r.DeletedAt != null);
    }

    [Fact]
    public async Task BulkUpsertAsync_SystemSweptSpan_IsRecreated()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        _auditContext.IsSystem = true;
        (await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live)).Should().NotBeEmpty();
        _auditContext.IsSystem = false;

        await _repository.BulkUpsertAsync([ConnectorSpan()], WriteOrigin.Live);

        var rows = await RowsForAsync("glooko-exercise-1");
        rows.Should().HaveCount(2);
        rows.Should().ContainSingle(r => r.DeletedAt == null);
    }

    [Fact]
    public async Task BulkUpsertAsync_SavesOnceAndDeduplicatesEveryNewSpanTogether()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "ov-stored"), WriteOrigin.Live);
        _mockDedup.Invocations.Clear();
        var savesBefore = _saves.Count;

        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 9, "ov-stored", endHour: 10),
            Span(StateSpanCategory.Override, "Custom", 10, "ov-a"),
            Span(StateSpanCategory.Override, "Custom", 11, "ov-b"),
            Span(StateSpanCategory.Exercise, "Running", 12, "ex-a"),
        ], WriteOrigin.Live);

        _saves.Count.Should().Be(savesBefore + 1);
        var rows = await LiveRowsAsync();
        var expectedIds = new[] { rows["ov-a"].Id, rows["ov-b"].Id, rows["ex-a"].Id };
        _mockDedup.Verify(d => d.DeduplicateBatchAsync(
            RecordType.StateSpan,
            It.Is<IReadOnlyList<DeduplicationInput>>(inputs =>
                inputs.Select(i => i.RecordId).SequenceEqual(expectedIds)),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockDedup.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task BulkUpsertAsync_ACancelledDedup_PropagatesAfterReportingTheCommittedWrite()
    {
        var changes = new RecordingRecordChanges();
        _mockDedup
            .Setup(d => d.DeduplicateBatchAsync(
                It.IsAny<RecordType>(), It.IsAny<IReadOnlyList<DeduplicationInput>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var repository = new StateSpanRepository(
            _context.AsFactory(), _mockDedup.Object, _auditContext, _logger.Object, changes);

        var act = () => repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Custom", 9, "ov-cancelled")], WriteOrigin.Live);

        var thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        changes.Changes.Select(c => c.RecordType).Should().Equal(typeof(StateSpan));
        CommittedWrite.TryGet<IReadOnlyList<StateSpanUpsert>>(thrown, out var committed).Should().BeTrue();
        committed!.Should().ContainSingle().Which.Span.OriginalId.Should().Be("ov-cancelled");
        (await LiveRowsAsync()).Should().ContainKey("ov-cancelled");
    }

    [Fact]
    public async Task BulkUpsertAsync_ALinkedWrite_AnnouncesTheWriteOnceAfterTheLink()
    {
        var order = new List<string>();
        var changes = new OrderRecordingChanges(order);
        _mockDedup
            .Setup(d => d.DeduplicateBatchAsync(
                It.IsAny<RecordType>(), It.IsAny<IReadOnlyList<DeduplicationInput>>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("linked"))
            .ReturnsAsync(new DeduplicationBatchResult(0, 0, 0, 0));
        var repository = new StateSpanRepository(
            _context.AsFactory(), _mockDedup.Object, _auditContext, _logger.Object, changes);

        await repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Custom", 9, "ov-linked")], WriteOrigin.Live);

        order.Should().Equal("linked", "reported");
    }

    [Fact]
    public async Task BulkUpsertAsync_AWriteThatReplacesAStoredSpan_NamesBothSpansTheLinkMoved()
    {
        await _repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Custom", 9, "ov-held")], WriteOrigin.Live);
        var held = (await LiveRowsAsync())["ov-held"].Id;
        var changes = new RecordingRecordChanges();
        _mockDedup
            .Setup(d => d.DeduplicateBatchAsync(
                It.IsAny<RecordType>(), It.IsAny<IReadOnlyList<DeduplicationInput>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeduplicationBatchResult(0, 0, 0, 0) { Hidden = [held] });
        var repository = new StateSpanRepository(
            _context.AsFactory(), _mockDedup.Object, _auditContext, _logger.Object, changes);

        await repository.BulkUpsertAsync([Span(StateSpanCategory.Exercise, "Running", 9, "ex-new")], WriteOrigin.Live);

        var change = changes.Changes.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ex-new");
        change.Hidden.Should().Equal(held);
        change.Replaced.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(held);
    }

    [Fact]
    public async Task BulkUpsertAsync_ADedupThatFails_IsLoggedAndTheUpsertReturns()
    {
        _mockDedup
            .Setup(d => d.DeduplicateBatchAsync(
                It.IsAny<RecordType>(), It.IsAny<IReadOnlyList<DeduplicationInput>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("dedup failed"));

        var written = await _repository.BulkUpsertAsync([Span(StateSpanCategory.Override, "Custom", 9, "ov-failed")], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Outcome.Should().Be(UpsertOutcome.Created);
        _logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<InvalidOperationException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task CreateActivitiesAsStateSpansAsync_DoesNotReturnASpanTheUserDeleted()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "act-deleted"), WriteOrigin.Live);
        (await _repository.DeleteStateSpanAsync("act-deleted", WriteOrigin.Live)).Should().NotBeEmpty();

        var created = await _repository.CreateActivitiesAsStateSpansAsync(
        [
            Span(StateSpanCategory.Exercise, "Running", 8, "act-deleted"),
            Span(StateSpanCategory.Illness, "Flu", 10, "act-fresh"),
        ], WriteOrigin.Live);

        created.Select(s => s.OriginalId).Should().Equal("act-fresh");
        created.SkippedDeleted.Should().Be(1);
        (await RowsForAsync("act-deleted")).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task CreateActivitiesAsStateSpansAsync_SavesOnceAndReturnsEverySpanInInputOrder()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "act-stored"), WriteOrigin.Live);
        var savesBefore = _saves.Count;

        var created = await _repository.CreateActivitiesAsStateSpansAsync(
        [
            Span(StateSpanCategory.Exercise, "Running", 8, "act-stored", endHour: 9),
            Span(StateSpanCategory.Illness, "Flu", 10, "act-a"),
            Span(StateSpanCategory.Travel, "Flight", 12, "act-b"),
        ], WriteOrigin.Live);

        _saves.Count.Should().Be(savesBefore + 1);
        created.Select(s => s.OriginalId).Should().Equal("act-stored", "act-a", "act-b");
        created[0].EndTimestamp.Should().Be(BatchDay.AddHours(9));
        created.Updated.Select(s => s.OriginalId).Should().Equal("act-stored");
        created.Unchanged.Should().BeEmpty();
        created.Created.Select(s => s.OriginalId).Should().Equal("act-a", "act-b");
        created.SkippedDeleted.Should().Be(0);
        (await RowsForAsync("act-stored")).Should().ContainSingle();
    }

    [Fact]
    public async Task CreateActivitiesAsStateSpansAsync_ASpanTheRowAlreadyHolds_IsUnchanged()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "act-stored"), WriteOrigin.Live);

        var written = await _repository.CreateActivitiesAsStateSpansAsync(
        [
            Span(StateSpanCategory.Exercise, "Running", 8, "act-stored"),
            Span(StateSpanCategory.Illness, "Flu", 10, "act-a"),
        ], WriteOrigin.Live);

        written.Unchanged.Select(s => s.OriginalId).Should().Equal("act-stored");
        written.Updated.Should().BeEmpty();
        written.Created.Select(s => s.OriginalId).Should().Equal("act-a");
    }

    // --- Restore and supersession ---

    private async Task<Guid> RowIdAsync(string originalId) => (await RowsForAsync(originalId)).Single().Id;

    private Task<bool> DeletedByUserAsync(Guid id) =>
        _context.StateSpans.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => EF.Property<bool>(s, "DeletedByUser"))
            .SingleAsync();

    [Fact]
    public async Task RestoreAsync_BringsBackAUserDeletedSpan_AndALaterSyncUpsertsIt()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var id = await RowIdAsync("glooko-exercise-1");
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);
        (await DeletedByUserAsync(id)).Should().BeTrue();

        var restored = await _repository.RestoreAsync(id, WriteOrigin.Live);

        restored.OriginalId.Should().Be("glooko-exercise-1");
        (await _repository.GetStateSpanByIdAsync("glooko-exercise-1")).Should().NotBeNull();
        (await DeletedByUserAsync(id)).Should().BeFalse();

        var resync = ConnectorSpan();
        resync.State = "Cycling";
        await _repository.UpsertStateSpanAsync(resync, WriteOrigin.Live);

        var rows = await RowsForAsync("glooko-exercise-1");
        rows.Should().ContainSingle().Which.State.Should().Be("Cycling");
        rows[0].DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task RestoreAsync_OfASpanThatIsNotDeleted_Throws()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        var id = await RowIdAsync("glooko-exercise-1");
        var act = () => _repository.RestoreAsync(id, WriteOrigin.Live);

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task RestoreAsync_RefusesASpanWhoseOriginalIdALiveSpanNowHolds()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var swept = await RowIdAsync("glooko-exercise-1");
        _auditContext.IsSystem = true;
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);
        _auditContext.IsSystem = false;
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        var act = () => _repository.RestoreAsync(swept, WriteOrigin.Live);

        await act.Should().ThrowAsync<RecreationBlockedException>().WithMessage("*glooko-exercise-1*");
        (await RowsForAsync("glooko-exercise-1")).Should().ContainSingle(r => r.Id == swept && r.DeletedAt != null);
    }

    [Fact]
    public async Task BulkRestoreAsync_ReportsALiveHeldOriginalIdAsAConflict_AndRestoresTheRest()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Illness, "Flu", 10, "act-b"), WriteOrigin.Live);
        var clashing = await RowIdAsync("glooko-exercise-1");
        var clear = await RowIdAsync("act-b");
        _auditContext.IsSystem = true;
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);
        _auditContext.IsSystem = false;
        await _repository.DeleteStateSpanAsync("act-b", WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);

        var result = await _repository.BulkRestoreAsync([clashing, clear], WriteOrigin.Live);

        result.Conflicts.Should().Equal(clashing);
        result.Restored.Select(s => s.OriginalId).Should().Equal("act-b");
        (await RowsForAsync("act-b")).Should().ContainSingle().Which.DeletedAt.Should().BeNull();
        (await RowsForAsync("glooko-exercise-1")).Should().ContainSingle(r => r.Id == clashing && r.DeletedAt != null);
    }

    [Fact]
    public async Task ResolveDeletedAsync_NamesADeletedSpanByTheIdReadsReturnForIt()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Illness, "Flu", 10, "act-live"), WriteOrigin.Live);
        var deleted = await RowIdAsync("glooko-exercise-1");
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);

        var byOriginalId = await _repository.ResolveDeletedAsync(["glooko-exercise-1", "act-live", "nope"]);
        var byRowId = await _repository.ResolveDeletedAsync([deleted.ToString()]);

        byOriginalId.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<Guid, DeletedStateSpan>(deleted, new("glooko-exercise-1", StateSpanCategory.Exercise)));
        byRowId.Keys.Should().Equal(byOriginalId.Keys);
        byRowId[deleted].SentId.Should().Be(deleted.ToString());
    }

    [Fact]
    public async Task ResolveDeletedAsync_NamesTheLatestDeletedOfSpansSharingAnOriginalId()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var swept = await RowIdAsync("glooko-exercise-1");
        _auditContext.IsSystem = true;
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);
        _auditContext.IsSystem = false;
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        var second = (await RowsForAsync("glooko-exercise-1")).Single(r => r.Id != swept).Id;
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);

        var named = await _repository.ResolveDeletedAsync(["glooko-exercise-1"]);

        named.Keys.Should().Equal(second);
    }

    [Fact]
    public async Task RestoreAsync_ByTheResolvedIdOfASpanWithAnOriginalId_BringsItBack()
    {
        await _repository.UpsertStateSpanAsync(ConnectorSpan(), WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("glooko-exercise-1", WriteOrigin.Live);

        var rowId = (await _repository.ResolveDeletedAsync(["glooko-exercise-1"])).Keys.Single();
        await _repository.RestoreAsync(rowId, WriteOrigin.Live);

        (await _repository.GetStateSpanByIdAsync("glooko-exercise-1")).Should().NotBeNull();
    }

    private async Task<(Guid Superseded, Guid Supersessor)> SupersededPairAsync(string supersessorSource)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "first"), WriteOrigin.Live);
        var second = Span(StateSpanCategory.Override, "Custom", 9, "second");
        second.Source = supersessorSource;
        await _repository.UpsertStateSpanAsync(second, WriteOrigin.Live);

        var first = (await LiveRowsAsync())["first"];
        var supersessor = await RowIdAsync("second");
        first.SupersededById.Should().Be(supersessor);
        return (first.Id, supersessor);
    }

    [Fact]
    public async Task DeleteStateSpanAsync_ReopensTheSpanItSuperseded()
    {
        await SupersededPairAsync("connector");

        await _repository.DeleteStateSpanAsync("second", WriteOrigin.Live);

        var first = (await LiveRowsAsync())["first"];
        first.SupersededById.Should().BeNull();
        first.EndTimestamp.Should().BeNull();
        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override, active: true))
            .Should().ContainSingle().Which.OriginalId.Should().Be("first");
    }

    [Fact]
    public async Task DeleteStateSpanAsync_EndsTheReopenedSpanAtItsNextLiveSuccessor()
    {
        await SupersededPairAsync("connector");
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "third"), WriteOrigin.Live);

        await _repository.DeleteStateSpanAsync("second", WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["first"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["first"].SupersededById.Should().Be(rows["third"].Id);
        rows["third"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DeleteStateSpanAsync_LeavesAnUploadedEndOnASpanPointingAtIt()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "second"), WriteOrigin.Live);
        var uploadedEnd = SpanEntity(
            _context.TenantId, StateSpanCategory.Override, "Custom", BatchDay.AddHours(8), BatchDay.AddHours(8.5));
        uploadedEnd.LegacyId = "first";
        uploadedEnd.SupersededById = await RowIdAsync("second");
        _context.StateSpans.Add(uploadedEnd);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await _repository.DeleteStateSpanAsync("second", WriteOrigin.Live);

        var first = (await LiveRowsAsync())["first"];
        first.SupersededById.Should().BeNull();
        first.EndTimestamp.Should().Be(BatchDay.AddHours(8.5));
    }

    [Fact]
    public async Task DeleteStateSpanAsync_PumpMode_ReopensPastALaterSpanOfAnotherState()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 8, "pm-first"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Automatic", 9, "pm-second"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, "Suspended", 10, "pm-suspended"), WriteOrigin.Live);

        await _repository.DeleteStateSpanAsync("pm-second", WriteOrigin.Live);

        var first = (await LiveRowsAsync())["pm-first"];
        first.EndTimestamp.Should().BeNull();
        first.SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task DeleteStateSpanAsync_ReopensPastASnapshotOfTheSameOverride()
    {
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "treatment", day.AddHours(8), "Loop", TreatmentMetadata("N Night", 0.9)), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "different", day.AddHours(9), "Loop", TreatmentMetadata("X Exercise", 0.5)), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(LoopOverride(
            "snapshot", day.AddHours(10), "loop://iPhone", DeviceStatusMetadata("Night", 0.9)), WriteOrigin.Live);
        (await LiveRowsAsync())["treatment"].EndTimestamp.Should().Be(day.AddHours(9));

        await _repository.DeleteStateSpanAsync("different", WriteOrigin.Live);

        var treatment = (await LiveRowsAsync())["treatment"];
        treatment.EndTimestamp.Should().BeNull("a snapshot of the same override does not end it");
        treatment.SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task RestoreAsync_OfADeletedSuperseder_EndsTheSpanItReopenedAgain()
    {
        var (_, supersessor) = await SupersededPairAsync("connector");
        await _repository.DeleteStateSpanAsync("second", WriteOrigin.Live);

        await _repository.RestoreAsync(supersessor, WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["first"].EndTimestamp.Should().Be(BatchDay.AddHours(9));
        rows["first"].SupersededById.Should().Be(supersessor);
        rows["second"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task RestoreAsync_OfASupersederBetweenTwoSpans_EndsTheEarlierAtItAndLeavesItEndedByTheLater()
    {
        var (_, supersessor) = await SupersededPairAsync("connector");
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "third"), WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("second", WriteOrigin.Live);
        (await LiveRowsAsync())["first"].EndTimestamp.Should().Be(BatchDay.AddHours(10));

        await _repository.RestoreAsync(supersessor, WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["first"].EndTimestamp.Should().Be(BatchDay.AddHours(9));
        rows["first"].SupersededById.Should().Be(supersessor);
        rows["second"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["second"].SupersededById.Should().Be(rows["third"].Id);
        rows["third"].EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task RestoreAsync_LeavesAnUploadedEndThatRunsPastTheRestoredSpan()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "first", endHour: 11), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "second"), WriteOrigin.Live);
        var second = await RowIdAsync("second");
        await _repository.DeleteStateSpanAsync("second", WriteOrigin.Live);

        await _repository.RestoreAsync(second, WriteOrigin.Live);

        var first = (await LiveRowsAsync())["first"];
        first.EndTimestamp.Should().Be(BatchDay.AddHours(11));
        first.SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task RestoreAsync_OfAPumpModeSpan_EndsAnOpenSpanOfItsOwnStateOnly()
    {
        var automatic = PumpModeState.Automatic.ToString();
        await _repository.UpsertStateSpanAsync(
            Span(StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), 9, "suspended"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, automatic, 10, "automatic"), WriteOrigin.Live);
        var suspended = await RowIdAsync("suspended");
        var restoredAutomatic = await RowIdAsync("automatic");
        await _repository.DeleteStateSpanAsync("suspended", WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("automatic", WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.PumpMode, automatic, 8, "open"), WriteOrigin.Live);

        await _repository.RestoreAsync(suspended, WriteOrigin.Live);

        (await LiveRowsAsync())["open"].EndTimestamp.Should().BeNull();

        await _repository.RestoreAsync(restoredAutomatic, WriteOrigin.Live);

        var open = (await LiveRowsAsync())["open"];
        open.EndTimestamp.Should().Be(BatchDay.AddHours(10));
        open.SupersededById.Should().Be(restoredAutomatic);
    }

    [Fact]
    public async Task BulkRestoreAsync_OfASourcesSpans_RebuildsTheSupersessionTheirDeleteUndid()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "kept"), WriteOrigin.Live);
        foreach (var (hour, id) in new[] { (9, "removed-1"), (10, "removed-2") })
        {
            var removed = Span(StateSpanCategory.Override, "Custom", hour, id);
            removed.Source = "removed-connector";
            await _repository.UpsertStateSpanAsync(removed, WriteOrigin.Live);
        }

        var removedIds = new[] { await RowIdAsync("removed-1"), await RowIdAsync("removed-2") };
        await _repository.DeleteStateSpanAsync("removed-2", WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("removed-1", WriteOrigin.Live);
        (await LiveRowsAsync())["kept"].EndTimestamp.Should().BeNull();

        await _repository.BulkRestoreAsync(removedIds, WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["kept"].EndTimestamp.Should().Be(BatchDay.AddHours(9));
        rows["kept"].SupersededById.Should().Be(removedIds[0]);
        rows["removed-1"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
        rows["removed-1"].SupersededById.Should().Be(removedIds[1]);
        rows["removed-2"].EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceBySourceAsync_UndoesTheSupersessionAPurgedSpanGaveAnotherSource(bool laterSpanWritten)
    {
        await SupersededPairAsync("seeder");
        var later = Span(StateSpanCategory.Override, "Custom", 10, "seeded-later");
        later.Source = "seeder";

        await _repository.ReplaceBySourceAsync("seeder", laterSpanWritten ? [later] : [], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows.Should().NotContainKey("second");
        rows["first"].EndTimestamp.Should().Be(laterSpanWritten ? BatchDay.AddHours(10) : (DateTime?)null);
        rows["first"].SupersededById.Should().Be(laterSpanWritten ? rows["seeded-later"].Id : (Guid?)null);
    }

    [Fact]
    public async Task ReplaceBySourceAsync_WritesItsOwnSpansAsGiven()
    {
        var early = Span(StateSpanCategory.Override, "Custom", 8, "seeded-early");
        var late = Span(StateSpanCategory.Override, "Custom", 10, "seeded-late");
        early.Source = late.Source = "seeder";

        await _repository.ReplaceBySourceAsync("seeder", [early, late], WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["seeded-early"].EndTimestamp.Should().BeNull();
        rows["seeded-early"].SupersededById.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreAsync_AnswersTheSuccessorTheRestoredSpanWasEndedAt(bool bulk)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "restored"), WriteOrigin.Live);
        var restoredId = await RowIdAsync("restored");
        await _repository.DeleteStateSpanAsync("restored", WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "arrived-meanwhile"), WriteOrigin.Live);
        var successor = await RowIdAsync("arrived-meanwhile");

        var answered = await RestoreAsync(restoredId, bulk);

        answered.EndTimestamp.Should().Be(BatchDay.AddHours(10));
        answered.SupersededById.Should().Be(successor.ToString());
        var stored = (await LiveRowsAsync())["restored"];
        stored.EndTimestamp.Should().Be(BatchDay.AddHours(10));
        stored.SupersededById.Should().Be(successor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreAsync_AnswersOpenASpanWhoseSupersederWasDeleted(bool bulk)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "restored"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 10, "superseder"), WriteOrigin.Live);
        var restoredId = await RowIdAsync("restored");
        await _repository.DeleteStateSpanAsync("restored", WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("superseder", WriteOrigin.Live);

        var answered = await RestoreAsync(restoredId, bulk);

        answered.EndTimestamp.Should().BeNull();
        answered.SupersededById.Should().BeNull();
        var stored = (await LiveRowsAsync())["restored"];
        stored.EndTimestamp.Should().BeNull();
        stored.SupersededById.Should().BeNull();
    }

    private async Task<StateSpan> RestoreAsync(Guid id, bool bulk) => bulk
        ? (await _repository.BulkRestoreAsync([id], WriteOrigin.Live)).Restored.Should().ContainSingle().Subject
        : await _repository.RestoreAsync(id, WriteOrigin.Live);

    [Fact]
    public async Task ReplaceBySourceAsync_ReopensADeletedSpanAPurgedSpanEnded_SoItsRestoreIsOpen()
    {
        var (superseded, _) = await SupersededPairAsync("seeder");
        await _repository.DeleteStateSpanAsync("first", WriteOrigin.Live);

        await _repository.ReplaceBySourceAsync("seeder", [], WriteOrigin.Live);

        var tombstone = (await RowsForAsync("first")).Should().ContainSingle().Subject;
        tombstone.DeletedAt.Should().NotBeNull();
        tombstone.EndTimestamp.Should().BeNull();
        tombstone.SupersededById.Should().BeNull();
        (await _repository.RestoreAsync(superseded, WriteOrigin.Live)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DeleteStateSpanAsync_LeavesAnUnrelatedSpansSupersededByAlone()
    {
        var (_, supersessor) = await SupersededPairAsync("connector");
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 7, "bystander"), WriteOrigin.Live);

        await _repository.DeleteStateSpanAsync("bystander", WriteOrigin.Live);

        (await LiveRowsAsync())["first"].SupersededById.Should().Be(supersessor);
    }

    // --- Removing a superseder that ended of its own accord ---

    private static StateSpan Suspension(int startHour, string originalId, int? endHour = null) =>
        Span(StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), startHour, originalId, endHour);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingASuspensionThatEndedOfItsOwnAccord_EndsTheSuspensionItCutAtThatEnd(bool purge)
    {
        await _repository.UpsertStateSpanAsync(Suspension(8, "pump"), WriteOrigin.Live);
        var cutter = Suspension(9, "cutter", endHour: 10);
        cutter.Source = DataSources.DemoService;
        await _repository.UpsertStateSpanAsync(cutter, WriteOrigin.Live);
        (await LiveRowsAsync())["pump"].EndTimestamp.Should().Be(BatchDay.AddHours(9));

        if (purge)
            await new DemoDataPurgeRepository(_context.AsFactory(), TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>())
                .PurgeAsync(CancellationToken.None);
        else
            await _repository.DeleteStateSpanAsync("cutter", WriteOrigin.Live);

        var released = (await LiveRowsAsync())["pump"];
        released.EndTimestamp.Should().Be(BatchDay.AddHours(10));
        released.SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task RemovingASuspensionThatEndedWhereTheNextBegins_EndsTheOneItCutThereForGood()
    {
        await _repository.UpsertStateSpanAsync(Suspension(8, "pump"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Suspension(9, "cutter", endHour: 10), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Suspension(10, "next"), WriteOrigin.Live);

        await _repository.DeleteStateSpanAsync("cutter", WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("next", WriteOrigin.Live);

        (await LiveRowsAsync())["pump"].EndTimestamp.Should().Be(BatchDay.AddHours(10));
    }

    [Fact]
    public async Task DeleteStateSpanAsync_AnOverrideThatEndedOfItsOwnAccord_ReopensTheOverrideItCut()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "first"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "second", endHour: 10), WriteOrigin.Live);
        (await LiveRowsAsync())["first"].EndTimestamp.Should().Be(BatchDay.AddHours(9));

        await _repository.DeleteStateSpanAsync("second", WriteOrigin.Live);

        var released = (await LiveRowsAsync())["first"];
        released.EndTimestamp.Should().BeNull();
        released.SupersededById.Should().BeNull();
    }

    // --- A supersession pointer a caller sends is never stored ---

    private static StateSpan SpanNamingASuperseder(string originalId)
    {
        var span = Span(StateSpanCategory.Override, "Custom", 8, originalId);
        span.SupersededById = Guid.CreateVersion7().ToString();
        return span;
    }

    [Fact]
    public async Task UpsertStateSpanAsync_InsertingASpanThatNamesASuperseder_StoresNoPointer()
    {
        var answered = await _repository.UpsertStateSpanAsync(SpanNamingASuperseder("planted"), WriteOrigin.Live);

        (await LiveRowsAsync())["planted"].SupersededById.Should().BeNull();
        answered.SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task BulkUpsertAsync_InsertingASpanThatNamesASuperseder_StoresNoPointer()
    {
        await _repository.BulkUpsertAsync([SpanNamingASuperseder("planted")], WriteOrigin.Live);

        (await LiveRowsAsync())["planted"].SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task ReplaceBySourceAsync_WritingASpanThatNamesASuperseder_StoresNoPointer()
    {
        var planted = SpanNamingASuperseder("planted");
        planted.Source = "seeder";

        await _repository.ReplaceBySourceAsync("seeder", [planted], WriteOrigin.Live);

        (await LiveRowsAsync())["planted"].SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task StoreDeletedAsync_StoringASpanThatNamesASuperseder_StoresNoPointer()
    {
        await new DecomposedTreatmentKeys(_context.AsFactory(), TimeProvider.System)
            .StoreDeletedAsync([], [SpanNamingASuperseder("planted")]);

        var row = await _context.StateSpans.IncludingDeleted().AsNoTracking().SingleAsync(s => s.LegacyId == "planted");
        row.DeletedAt.Should().NotBeNull();
        row.SupersededById.Should().BeNull();
    }

    private sealed class RecordingChanges : IRecordChangePublisher
    {
        public List<RecordTypeChange> Announced { get; } = [];

        public Task PublishAsync(RecordsChanged batch, CancellationToken ct)
        {
            Announced.AddRange(batch.Changes.Where(c => c.HasRecords));
            return Task.CompletedTask;
        }
    }

    private (StateSpanRepository Repository, RecordingChanges Changes) AnnouncingRepository(NocturneDbContext? context = null)
    {
        var changes = new RecordingChanges();
        return (new StateSpanRepository(
            (context ?? _context).AsFactory(), _mockDedup.Object, _auditContext, _logger.Object, changes), changes);
    }

    [Fact]
    public async Task UpdateStateSpanAsync_MovingASpanOutOfDataExclusion_AnnouncesItsOldFormAmongTheDeleted()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(
            Span(StateSpanCategory.DataExclusion, nameof(DataExclusionState.UserMarked), 8, "excl-move", endHour: 9),
            WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.UpdateStateSpanAsync(
            "excl-move", Span(StateSpanCategory.Exercise, "Walking", 8, "excl-move", endHour: 9), WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.Exercise);
        change.Deleted.Cast<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.DataExclusion);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task UpsertStateSpanAsync_AnnouncesTheCreatedSpanWithTheOriginItWasGiven(WriteOrigin origin)
    {
        var (repository, changes) = AnnouncingRepository();

        var created = await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-new"), origin);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.RecordType.Should().Be(typeof(StateSpan));
        change.Origin.Should().Be(origin);
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.Id.Should().Be(created.Id);
        change.Updated.Should().BeEmpty();
        change.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_ASpanSentAgainUnchanged_AnnouncesNoSpan()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-same"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-same"), WriteOrigin.Live);

        changes.Announced.Should().BeEmpty();
    }

    [Fact]
    public async Task UpsertStateSpanAsync_ASpanThatChanged_AnnouncesItUpdated()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-edit"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Boosted", 8, "ov-edit"), WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Should().BeEmpty();
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.State.Should().Be("Boosted");
        change.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task BulkUpsertAsync_AFoldMovingASpanToAnotherCategory_NamesItsOldFormAmongTheDeleted()
    {
        var (repository, changes) = AnnouncingRepository();
        var first = await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-move"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.BulkUpsertAsync([Span(StateSpanCategory.TemporaryTarget, "Custom", 8, "ov-move")], WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.TemporaryTarget);
        var vacated = change.Deleted.Cast<StateSpan>().Should().ContainSingle().Subject;
        vacated.Category.Should().Be(StateSpanCategory.Override);
        vacated.Id.Should().Be(first.Id);
    }

    /// <summary>An edit that sends no end hands back the stored one, as the v4 update does.</summary>
    [Theory]
    [InlineData(11, 10)]
    [InlineData(8, 7)]
    public async Task UpdateStateSpanAsync_ASpanThatWouldEndBeforeItStarts_IsRefusedWithBothTimes_AndNothingIsStoredOrAnnounced(
        int startHour, int endHour)
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "ex-refused", endHour: 10), WriteOrigin.Backfill);
        changes.Announced.Clear();

        var edit = () => repository.UpdateStateSpanAsync(
            "ex-refused", Span(StateSpanCategory.Exercise, "Walking", startHour, "ex-refused", endHour), WriteOrigin.Live);

        var refused = (await edit.Should().ThrowAsync<StateSpanEndsBeforeStartException>()).Which;
        (refused.Start, refused.End).Should().Be((BatchDay.AddHours(startHour), BatchDay.AddHours(endHour)));
        changes.Announced.Should().BeEmpty();
        var row = (await LiveRowsAsync())["ex-refused"];
        (row.State, row.StartTimestamp, row.EndTimestamp).Should().Be(("Running", BatchDay.AddHours(8), (DateTime?)BatchDay.AddHours(10)));
        row.WrittenLive.Should().BeFalse("a refused edit gives write-back nothing to send");
    }

    [Fact]
    public async Task UpdateStateSpanAsync_ASpanMovedToItsOwnEnd_IsStoredWithNoLength()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "ex-zero", endHour: 10), WriteOrigin.Live);

        await _repository.UpdateStateSpanAsync("ex-zero", Span(StateSpanCategory.Exercise, "Running", 10, "ex-zero", endHour: 10), WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ex-zero"];
        (row.StartTimestamp, row.EndTimestamp).Should().Be((BatchDay.AddHours(10), (DateTime?)BatchDay.AddHours(10)));
    }

    /// <summary>The end is the start of the span that followed, so it does not hold the moved span back.</summary>
    [Fact]
    public async Task UpdateStateSpanAsync_ASpanMovedPastTheEndSupersessionGaveIt_OpensAndSettlesAgain()
    {
        await SeedOverrideChainAsync();

        await _repository.UpdateStateSpanAsync("ov-a", Span(StateSpanCategory.Override, "Custom", 12, "ov-a", endHour: 10), WriteOrigin.Live);

        var rows = await LiveRowsAsync();
        rows["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(14));
        rows["ov-a"].SupersededById.Should().Be(rows["ov-c"].Id);
    }

    [Fact]
    public async Task UpdateStateSpanAsync_ASpanMovedPastItsSupersededEndIntoAnotherExclusiveCategory_Opens()
    {
        await SeedOverrideChainAsync();

        await _repository.UpdateStateSpanAsync("ov-a", Span(StateSpanCategory.TemporaryTarget, "Custom", 12, "ov-a", endHour: 10), WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-a"];
        row.EndTimestamp.Should().BeNull();
        row.SupersededById.Should().BeNull();
    }

    /// <summary>No later span would end it there, and an open data exclusion leaves every later reading out.</summary>
    [Theory]
    [InlineData(StateSpanCategory.Exercise)]
    [InlineData(StateSpanCategory.DataExclusion)]
    public async Task UpdateStateSpanAsync_ASpanMovedPastItsSupersededEndIntoACategoryNothingSupersedes_IsRefused(StateSpanCategory category)
    {
        await SeedOverrideChainAsync();

        var edit = () => _repository.UpdateStateSpanAsync("ov-a", Span(category, "Custom", 12, "ov-a", endHour: 10), WriteOrigin.Live);

        var refused = (await edit.Should().ThrowAsync<StateSpanEndsBeforeStartException>()).Which;
        (refused.Start, refused.End).Should().Be((BatchDay.AddHours(12), BatchDay.AddHours(10)));
        var row = (await LiveRowsAsync())["ov-a"];
        (row.Category, row.StartTimestamp, row.EndTimestamp).Should().Be(("Override", BatchDay.AddHours(8), (DateTime?)BatchDay.AddHours(10)));
    }

    [Fact]
    public async Task UpdateStateSpanAsync_AnOpenSpanMovedToDataExclusion_IsRefused_AndNothingIsStoredOrAnnounced()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "ex-open"), WriteOrigin.Backfill);
        changes.Announced.Clear();

        var edit = () => repository.UpdateStateSpanAsync(
            "ex-open", Span(StateSpanCategory.DataExclusion, "Running", 8, "ex-open"), WriteOrigin.Live);

        await edit.Should().ThrowAsync<DataExclusionWithoutEndException>();
        changes.Announced.Should().BeEmpty();
        var row = (await LiveRowsAsync())["ex-open"];
        (row.Category, row.EndTimestamp).Should().Be((nameof(StateSpanCategory.Exercise), (DateTime?)null));
    }

    [Fact]
    public async Task UpdateStateSpanAsync_ASupersededSpanMovedToDataExclusion_KeepsTheEndItRead()
    {
        await SeedOverrideChainAsync();

        await _repository.UpdateStateSpanAsync(
            "ov-a", Span(StateSpanCategory.DataExclusion, "UserMarked", 8, "ov-a", endHour: 10), WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("ov-b", WriteOrigin.Live);

        var row = (await LiveRowsAsync())["ov-a"];
        (row.Category, row.EndTimestamp, row.SupersededById)
            .Should().Be((nameof(StateSpanCategory.DataExclusion), (DateTime?)BatchDay.AddHours(10), (Guid?)null));
    }

    /// <summary>One stored before the rule keeps its effect until an edit ends it or moves it to another category.</summary>
    [Theory]
    [InlineData(StateSpanCategory.DataExclusion, null, true)]
    [InlineData(StateSpanCategory.DataExclusion, 9, false)]
    [InlineData(StateSpanCategory.Illness, null, false)]
    public async Task UpdateStateSpanAsync_AStoredOpenDataExclusion_TakesOnlyAnEditThatStopsItBeingOne(
        StateSpanCategory category, int? endHour, bool refused)
    {
        await SeedOpenExclusionAsync("excl-open");

        var edit = () => _repository.UpdateStateSpanAsync(
            "excl-open", Span(category, "Edited", 8, "excl-open", endHour), WriteOrigin.Live);

        if (refused)
            await edit.Should().ThrowAsync<DataExclusionWithoutEndException>();
        else
            await edit.Should().NotThrowAsync();
        var row = (await LiveRowsAsync())["excl-open"];
        (row.Category, row.State, row.EndTimestamp).Should().Be((
            category.ToString(),
            refused ? nameof(DataExclusionState.UserMarked) : "Edited",
            endHour is { } end ? BatchDay.AddHours(end) : (DateTime?)null));
    }

    [Fact]
    public async Task RestoreAsync_AStoredOpenDataExclusion_ComesBackAsItWasDeleted()
    {
        await SeedOpenExclusionAsync("excl-restored");
        var id = await RowIdAsync("excl-restored");
        await _repository.DeleteStateSpanAsync("excl-restored", WriteOrigin.Live);

        var restored = await _repository.RestoreAsync(id, WriteOrigin.Live);

        restored.LeavesOutEveryLaterReading().Should().BeTrue();
    }

    private async Task SeedOpenExclusionAsync(string originalId)
    {
        await _repository.UpsertStateSpanAsync(
            Span(StateSpanCategory.DataExclusion, nameof(DataExclusionState.UserMarked), 8, originalId, endHour: 9), WriteOrigin.Live);
        await _context.StateSpans.Where(s => s.LegacyId == originalId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndTimestamp, (DateTime?)null));
        _context.ChangeTracker.Clear();
    }

    private Task SeedOverrideChainAsync() => _repository.BulkUpsertAsync(
    [
        Span(StateSpanCategory.Override, "Custom", 8, "ov-a"),
        Span(StateSpanCategory.Override, "Custom", 10, "ov-b"),
        Span(StateSpanCategory.Override, "Custom", 14, "ov-c"),
    ], WriteOrigin.Live);

    /// <summary>A V1 or V3 upload and a connector's are stored as sent.</summary>
    [Fact]
    public async Task UpsertStateSpanAsync_ASpanThatEndsBeforeItStarts_IsStoredAsSent()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Exercise, "Running", 8, "ex-sent", endHour: 7), WriteOrigin.Live);

        (await LiveRowsAsync())["ex-sent"].EndTimestamp.Should().Be(BatchDay.AddHours(7));
    }

    [Fact]
    public async Task UpdateStateSpanAsync_ASpanMovedToAnotherCategory_NamesItsOldFormAmongTheDeleted()
    {
        var (repository, changes) = AnnouncingRepository();
        var first = await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-edit-move"), WriteOrigin.Live);
        changes.Announced.Clear();
        var edited = Span(StateSpanCategory.TemporaryTarget, "Custom", 8, "ov-edit-move");
        edited.Id = first.Id;

        await repository.UpdateStateSpanAsync(first.Id!, edited, WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.TemporaryTarget);
        change.Deleted.Cast<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.Override);
    }

    [Fact]
    public async Task UpdateStateSpansAsync_AnnouncesOnlyTheSpansItChanged()
    {
        var (repository, changes) = AnnouncingRepository();
        var kept = await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-kept"), WriteOrigin.Live);
        var edited = await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 20, "ov-edited"), WriteOrigin.Live);
        changes.Announced.Clear();
        edited.State = "Boosted";

        await repository.UpdateStateSpansAsync([kept, edited], WriteOrigin.Backfill);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Backfill);
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-edited");
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task DeleteStateSpanAsync_AnnouncesTheDeletedSpansWithTheOriginItWasGiven(WriteOrigin origin)
    {
        var (repository, changes) = AnnouncingRepository();
        var created = await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-gone"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.DeleteStateSpanAsync("ov-gone", origin);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Origin.Should().Be(origin);
        change.Deleted.Cast<StateSpan>().Should().ContainSingle().Which.Id.Should().Be(created.Id);
        change.Created.Should().BeEmpty();
        change.Updated.Should().BeEmpty();
    }

    /// <summary>Runs <paramref name="before"/> as a context is about to begin its first transaction.</summary>
    private sealed class BeforeFirstTransaction(Func<Task> before) : DbTransactionInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<System.Data.Common.DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!_ran)
            {
                _ran = true;
                await before();
            }

            return result;
        }
    }

    /// <summary>
    /// A span hidden between the read that finds it and the transaction that deletes it is judged by its stored flag.
    /// It had ended the shown one, which is open again and announced.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithdrawStateSpanAsync_OfAHiddenCopy_AnnouncesOnlyThatCopyAsDeleted(bool hiddenAfterRead)
    {
        var link = () => Task.CompletedTask;
        await using var context = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>(_db.Options)
                .AddInterceptors(new BeforeFirstTransaction(() => link())).Options)
        {
            TenantId = TestTenantId,
        };
        context.AttributedTo(_auditContext);
        var (seeding, _) = AnnouncingRepository();
        var (repository, changes) = AnnouncingRepository(context);
        await seeding.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-shown"), WriteOrigin.Live);
        await seeding.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 20, "ov-hidden"), WriteOrigin.Live);
        var hidden = await RowIdAsync("ov-hidden");
        var shown = await RowIdAsync("ov-shown");
        Task LinkAsync() => DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, shown, hidden);
        if (hiddenAfterRead)
            link = LinkAsync;
        else
            await LinkAsync();

        var withdrawn = await repository.WithdrawStateSpanAsync(hidden.ToString(), StateSpanCategory.Override, WriteOrigin.Live);

        withdrawn.Should().ContainSingle().Which.OriginalId.Should().Be("ov-hidden");
        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Deleted.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-hidden");
        change.Created.Should().BeEmpty();
        var reopened = change.Updated.Cast<StateSpan>().Should().ContainSingle().Subject;
        (reopened.OriginalId, reopened.EndTimestamp).Should().Be(("ov-shown", (DateTime?)null));
        change.Hidden.Should().BeEmpty();
        (await RowsForAsync("ov-shown")).Single().DeletedAt.Should().BeNull();
        var row = (await RowsForAsync("ov-hidden")).Single();
        row.DeletedAt.Should().NotBeNull();
        row.IsDuplicate.Should().BeTrue();
    }

    /// <summary>An override reads show, and a copy of it they hide.</summary>
    private async Task<(Guid Shown, Guid Hidden)> SeedCopiesAsync()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-shown", endHour: 9), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 20, "ov-hidden", endHour: 22), WriteOrigin.Live);
        var (shown, hidden) = (await RowIdAsync("ov-shown"), await RowIdAsync("ov-hidden"));
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, shown, hidden);
        return (shown, hidden);
    }

    public enum SpanWrite
    {
        Upsert,
        Fold,
        Edit,
        Rewrite,
    }

    [Theory]
    [InlineData(SpanWrite.Upsert, false)]
    [InlineData(SpanWrite.Upsert, true)]
    [InlineData(SpanWrite.Fold, false)]
    [InlineData(SpanWrite.Fold, true)]
    [InlineData(SpanWrite.Edit, false)]
    [InlineData(SpanWrite.Edit, true)]
    [InlineData(SpanWrite.Rewrite, false)]
    [InlineData(SpanWrite.Rewrite, true)]
    public async Task AWriteOfAStoredSpan_IsAnnouncedAsHiddenOnlyWhenReadsHideTheSpan(SpanWrite write, bool ofTheHiddenCopy)
    {
        var (_, hidden) = await SeedCopiesAsync();
        var (repository, changes) = AnnouncingRepository();
        var span = ofTheHiddenCopy
            ? Span(StateSpanCategory.Override, "Custom", 20, "ov-hidden", endHour: 21)
            : Span(StateSpanCategory.Override, "Custom", 8, "ov-shown", endHour: 10);
        span.Id = span.OriginalId;

        await (write switch
        {
            SpanWrite.Upsert => repository.UpsertStateSpanAsync(span, WriteOrigin.Live),
            SpanWrite.Fold => repository.UpdateStateSpansAsync([span], WriteOrigin.Live),
            SpanWrite.Edit => repository.UpdateStateSpanAsync(span.OriginalId!, span, WriteOrigin.Live),
            SpanWrite.Rewrite => (Task)repository.RewriteFromUpstreamAsync("connector", [span], WriteOrigin.Live),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
        });

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be(span.OriginalId);
        change.Hidden.Should().Equal(ofTheHiddenCopy ? [hidden] : Array.Empty<Guid>());
        change.Replaced.Should().BeEmpty();
    }

    /// <summary>The delete took both copies, so a restore of either brings both back, and reads show the primary again.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ARestoreOfOneCopy_AnnouncesBothCopiesAndMarksTheOneReadsHide(bool bulk, bool ofTheHiddenCopy)
    {
        var (shown, hidden) = await SeedCopiesAsync();
        var (repository, changes) = AnnouncingRepository();
        await repository.DeleteStateSpanAsync("ov-shown", WriteOrigin.Live);
        changes.Announced.Clear();
        var asked = ofTheHiddenCopy ? hidden : shown;

        var answered = bulk
            ? (await repository.BulkRestoreAsync([asked], WriteOrigin.Live)).Restored
            : [await repository.RestoreAsync(asked, WriteOrigin.Live)];

        answered.Should().ContainSingle().Which.RecordId.Should().Be(asked);
        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Select(s => s.RecordId).Should().BeEquivalentTo(new Guid?[] { shown, hidden });
        change.Updated.Should().BeEmpty();
        change.Hidden.Should().Equal(hidden);
        change.Replaced.Should().BeEmpty();
    }

    /// <summary>
    /// The device's own span was hidden when it was deleted. Restored, it outranks the relay's copy reads show, so it
    /// is announced as shown although its row was read with the flag set, and the relay's copy as hidden.
    /// </summary>
    [Fact]
    public async Task ARestoreThatTakesItsGroupBack_AnnouncesTheReplacedSpanAsHidden()
    {
        var relayed = Span(StateSpanCategory.Override, "Custom", 8, "ov-relayed", endHour: 9);
        relayed.Source = DataSources.TidepoolConnector;
        await _repository.UpsertStateSpanAsync(relayed, WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 20, "ov-own", endHour: 22), WriteOrigin.Live);
        var (relay, own) = (await RowIdAsync("ov-relayed"), await RowIdAsync("ov-own"));
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, relay, own);
        await _repository.WithdrawStateSpanAsync("ov-own", StateSpanCategory.Override, WriteOrigin.Live);
        var (repository, changes) = AnnouncingRepository();

        await repository.RestoreAsync(own, WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(own);
        change.Updated.Should().BeEmpty();
        change.Hidden.Should().Equal(relay);
        change.Replaced.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(relay);
        (await RowsForAsync("ov-own")).Single().IsDuplicate.Should().BeFalse();
        (await RowsForAsync("ov-relayed")).Single().IsDuplicate.Should().BeTrue();
    }

    /// <summary>The relay's copy headed the group when each was deleted, by a delete of its own.</summary>
    [Fact]
    public async Task ARestoreOfTwoCopies_WhereOneTakesTheGroupFromTheOther_AnnouncesTheOtherAsHidden()
    {
        var relayed = Span(StateSpanCategory.Override, "Custom", 8, "ov-relayed", endHour: 9);
        relayed.Source = DataSources.TidepoolConnector;
        await _repository.UpsertStateSpanAsync(relayed, WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 20, "ov-own", endHour: 22), WriteOrigin.Live);
        var (relay, own) = (await RowIdAsync("ov-relayed"), await RowIdAsync("ov-own"));
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, relay, own);
        await _repository.WithdrawStateSpanAsync("ov-own", StateSpanCategory.Override, WriteOrigin.Live);
        await _repository.DeleteStateSpanAsync("ov-relayed", WriteOrigin.Live);
        var (repository, changes) = AnnouncingRepository();

        await repository.BulkRestoreAsync([relay, own], WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Select(s => s.RecordId).Should().BeEquivalentTo(new Guid?[] { relay, own });
        change.Updated.Should().BeEmpty();
        change.Hidden.Should().Equal(relay);
        change.Replaced.Should().BeEmpty();
        (await RowsForAsync("ov-own")).Single().IsDuplicate.Should().BeFalse();
        (await RowsForAsync("ov-relayed")).Single().IsDuplicate.Should().BeTrue();
    }

    public enum NeighbourWrite
    {
        Upsert,
        Fold,
        Edit,
        Rewrite,
        Delete,
        Restore,
    }

    /// <summary>
    /// The first override of a chain of three ends where the second starts. A write that moves, deletes or restores the
    /// second moves that end.
    /// </summary>
    [Theory]
    [InlineData(NeighbourWrite.Upsert, 11)]
    [InlineData(NeighbourWrite.Fold, 11)]
    [InlineData(NeighbourWrite.Edit, 11)]
    [InlineData(NeighbourWrite.Rewrite, 11)]
    [InlineData(NeighbourWrite.Delete, 14)]
    [InlineData(NeighbourWrite.Restore, 10)]
    public async Task AWriteThatMovesTheEndOfAnotherSpan_AnnouncesThatSpanOnceAsStored(NeighbourWrite write, int endHour)
    {
        await SeedOverrideChainAsync();
        var second = await RowIdAsync("ov-b");
        if (write == NeighbourWrite.Restore)
            await _repository.DeleteStateSpanAsync("ov-b", WriteOrigin.Live);
        var moved = Span(StateSpanCategory.Override, "Custom", 11, "ov-b", endHour: 14);
        moved.Id = moved.OriginalId;
        var (repository, changes) = AnnouncingRepository();

        await (write switch
        {
            NeighbourWrite.Upsert => repository.UpsertStateSpanAsync(moved, WriteOrigin.Live),
            NeighbourWrite.Fold => repository.UpdateStateSpansAsync([moved], WriteOrigin.Live),
            NeighbourWrite.Edit => repository.UpdateStateSpanAsync("ov-b", moved, WriteOrigin.Live),
            NeighbourWrite.Rewrite => repository.RewriteFromUpstreamAsync("connector", [moved], WriteOrigin.Live),
            NeighbourWrite.Delete => repository.DeleteStateSpanAsync("ov-b", WriteOrigin.Live),
            NeighbourWrite.Restore => (Task)repository.RestoreAsync(second, WriteOrigin.Live),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
        });

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Concat(change.Updated).Concat(change.Deleted).Cast<StateSpan>().Select(s => s.OriginalId)
            .Should().BeEquivalentTo("ov-a", "ov-b");
        change.Updated.Cast<StateSpan>().Should().ContainSingle(s => s.OriginalId == "ov-a")
            .Which.EndTimestamp.Should().Be(BatchDay.AddHours(endHour));
        change.Settled.Should().Equal(await RowIdAsync("ov-a"));
        change.Hidden.Should().BeEmpty();
        (await LiveRowsAsync())["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(endHour));
    }

    [Fact]
    public async Task AWriteThatMovesTheEndOfAHiddenSpan_AnnouncesThatSpanAsHidden()
    {
        await SeedOverrideChainAsync();
        var hidden = await RowIdAsync("ov-a");
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primary: null, hidden);
        var (repository, changes) = AnnouncingRepository();

        await repository.DeleteStateSpanAsync("ov-b", WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(hidden);
        change.Hidden.Should().Equal(hidden);
    }

    [Fact]
    public async Task ABackfillThatMovesTheEndOfAnotherSpan_NamesThatSpanAsSettled()
    {
        await SeedOverrideChainAsync();
        var (repository, changes) = AnnouncingRepository();

        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 9, "ov-new"), WriteOrigin.Backfill);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-new");
        var settled = change.Updated.Cast<StateSpan>().Should().ContainSingle().Subject;
        (settled.OriginalId, settled.EndTimestamp).Should().Be(("ov-a", (DateTime?)BatchDay.AddHours(9)));
        change.Settled.Should().Equal(await RowIdAsync("ov-a"));
        (await LiveRowsAsync())["ov-a"].EndTimestamp.Should().Be(BatchDay.AddHours(9));
    }

    [Fact]
    public async Task ADemoPurge_AnnouncesTheSpanItOpenedAfterTheTypesItWrote()
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        var demo = Span(StateSpanCategory.Override, "Custom", 10, "ov-demo");
        demo.Source = DataSources.DemoService;
        await _repository.UpsertStateSpanAsync(demo, WriteOrigin.Live);
        var changes = new RecordingRecordChanges();

        await new DemoDataPurgeRepository(
                _context.AsFactory(), TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>(), changes)
            .PurgeAsync(CancellationToken.None);

        changes.Batches.Should().HaveCount(2);
        changes.Batches[0].Changes.Should().Contain(c => c.RecordType == typeof(StateSpan)).And.NotContain(c => c.HasRecords);
        await AssertReopenedAsync(changes.Batches[1], "ov-a", end: null);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task ReplaceBySourceAsync_AnnouncesTheEndItMovedOfAnotherSourcesSpan(WriteOrigin origin)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-a"), WriteOrigin.Live);
        var seeded = Span(StateSpanCategory.Override, "Custom", 10, "ov-seed");
        seeded.Source = "seeder";
        await _repository.UpsertStateSpanAsync(seeded, WriteOrigin.Live);
        var (repository, changes) = AnnouncingRepository();
        var later = Span(StateSpanCategory.Override, "Custom", 12, "ov-seed");
        later.Source = "seeder";

        await repository.ReplaceBySourceAsync("seeder", [later], origin);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Select(s => (s.OriginalId, s.EndTimestamp))
            .Should().Equal(("ov-a", (DateTime?)BatchDay.AddHours(12)));
        change.Settled.Should().ContainSingle();
    }

    /// <summary>A later step of the delete can delete a span an earlier step opened.</summary>
    [Fact]
    public async Task ReopenedSpans_AnnouncesOnlyTheSpansThatAreLive_AsStored()
    {
        await SeedOverrideChainAsync();
        var (gone, hidden, kept) = (await RowIdAsync("ov-a"), await RowIdAsync("ov-b"), await RowIdAsync("ov-c"));
        await _repository.DeleteStateSpanAsync("ov-a", WriteOrigin.Live);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primary: null, hidden);
        var changes = new RecordingRecordChanges();

        await ReopenedSpans.AnnounceAsync(_context, [gone, hidden, kept], changes, logger: null);
        await ReopenedSpans.AnnounceAsync(_context, [gone], changes, logger: null);
        await ReopenedSpans.AnnounceAsync(_context, [], changes, logger: null);

        var change = changes.Changes.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Updated.Cast<StateSpan>().Select(s => s.RecordId).Should().BeEquivalentTo(new Guid?[] { hidden, kept });
        change.Settled.Should().BeEquivalentTo([hidden, kept]);
        change.Hidden.Should().Equal(hidden);
    }

    private async Task AssertReopenedAsync(RecordsChanged batch, string originalId, DateTime? end)
    {
        var change = batch.Changes.Should().ContainSingle().Subject;
        (change.RecordType, change.Origin).Should().Be((typeof(StateSpan), WriteOrigin.Live));
        change.Created.Concat(change.Deleted).Should().BeEmpty();
        var span = change.Updated.Cast<StateSpan>().Should().ContainSingle().Subject;
        (span.OriginalId, span.EndTimestamp).Should().Be((originalId, end));
        change.Settled.Should().Equal(await RowIdAsync(originalId));
    }

    /// <summary>The batch sends the first override as stored, and its new span ends it.</summary>
    [Fact]
    public async Task ASpanSentAsStoredThatItsOwnBatchEnds_IsAnnouncedAsUpdated()
    {
        await SeedOverrideChainAsync();
        var (repository, changes) = AnnouncingRepository();

        await repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Override, "Custom", 8, "ov-a"),
            Span(StateSpanCategory.Override, "Custom", 9, "ov-new"),
        ], WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-new");
        var ended = change.Updated.Cast<StateSpan>().Should().ContainSingle().Subject;
        (ended.OriginalId, ended.EndTimestamp).Should().Be(("ov-a", (DateTime?)BatchDay.AddHours(9)));
    }

    [Fact]
    public async Task ACarryOfAHiddenSuspension_IsAnnouncedAsHidden()
    {
        var key = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());
        await _repository.UpsertStateSpanAsync(
            Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), 8, key), WriteOrigin.Backfill);
        var hidden = await RowIdAsync(key);
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primary: null, hidden);
        var (repository, changes) = AnnouncingRepository();

        await repository.CarryPumpModeSpansAsync(
            new Dictionary<string, DateTime> { [key] = BatchDay.AddYears(-1) }, WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(hidden);
        change.Hidden.Should().Equal(hidden);
    }

    [Fact]
    public async Task RestoreAsync_AnnouncesTheRestoredSpanAsCreated()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-back"), WriteOrigin.Live);
        var rowId = await RowIdAsync("ov-back");
        await repository.DeleteStateSpanAsync("ov-back", WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.RestoreAsync(rowId, WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-back");
    }

    [Fact]
    public async Task UpdateStateSpansAsync_ASpanAPersonMovedSinceTheFoldReadIt_StaysAsThePersonLeftIt()
    {
        var (repository, changes) = AnnouncingRepository();
        var read = await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-moved"), WriteOrigin.Live);
        await repository.UpdateStateSpanAsync("ov-moved", Span(StateSpanCategory.Illness, "Flu", 8, "ov-moved"), WriteOrigin.Live);
        changes.Announced.Clear();
        read.EndTimestamp = BatchDay.AddHours(9);

        var updated = await repository.UpdateStateSpansAsync([read], WriteOrigin.Live);

        updated.Should().Equal([null]);
        var row = (await RowsForAsync("ov-moved")).Single();
        (row.Category, row.State, row.EndTimestamp).Should().Be((nameof(StateSpanCategory.Illness), "Flu", null));
        changes.Announced.SelectMany(c => c.Created.Concat(c.Updated).Concat(c.Deleted)).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateStateSpansAsync_AKeyAnotherRowHoldsSinceTheFoldReadIt_LeavesThatRow()
    {
        var read = await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-key"), WriteOrigin.Live);
        await _repository.UpdateStateSpanAsync("ov-key", Span(StateSpanCategory.Override, "Custom", 8, "ov-other-key"), WriteOrigin.Live);
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Eating", 12, "ov-key", endHour: 13), WriteOrigin.Live);
        read.EndTimestamp = BatchDay.AddHours(9);

        (await _repository.UpdateStateSpansAsync([read], WriteOrigin.Live)).Should().Equal([null]);

        var row = (await RowsForAsync("ov-key")).Single();
        (row.State, row.StartTimestamp, row.EndTimestamp).Should().Be(("Eating", BatchDay.AddHours(12), BatchDay.AddHours(13)));
    }

    [Fact]
    public async Task GetStateSpansKeyedAsync_ReadsTheRowOfEachKeyWhateverItsCategory()
    {
        await _repository.BulkUpsertAsync(
        [
            Span(StateSpanCategory.Exercise, "Run", 8, "k-run", endHour: 9),
            Span(StateSpanCategory.Illness, "Flu", 10, "k-flu"),
            Span(StateSpanCategory.Illness, "Flu", 11, "k-other"),
        ], WriteOrigin.Live);
        var hidden = await RowIdAsync("k-flu");
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primary: null, hidden);

        var read = await _repository.GetStateSpansKeyedAsync(["k-run", "k-flu", "k-none"]);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo("k-run", "k-flu");
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_AMovedCategory_AnnouncesTheOldFormAsDeleted()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-up"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.RewriteFromUpstreamAsync(
            "connector", [Span(StateSpanCategory.TemporaryTarget, "Custom", 8, "ov-up")], WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.TemporaryTarget);
        change.Deleted.Cast<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.Override);
    }

    [Fact]
    public async Task RewriteFromUpstreamAsync_AnUnchangedSpan_AnnouncesNothing()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-same"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.RewriteFromUpstreamAsync(
            "connector", [Span(StateSpanCategory.Override, "Custom", 8, "ov-same")], WriteOrigin.Live);

        changes.Announced.Should().BeEmpty();
    }

    private async Task SeedKeyedSuspensionsAsync(StateSpanRepository repository, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var snapshot = new PumpSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                Timestamp = BatchDay.AddMinutes(i),
                SysUpdatedAt = BatchDay.AddMinutes(i),
            };
            _context.PumpSnapshots.Add(snapshot);
            await repository.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = PumpModeState.Suspended.ToString(),
                StartTimestamp = BatchDay.AddMinutes(i),
                EndTimestamp = BatchDay.AddMinutes(i).AddSeconds(30),
                Source = "pump",
                // SQLite renders a Guid in upper case where the key is built in the query.
                OriginalId = PumpSuspensionSpanKeys.StatusPrefix + snapshot.Id.ToString().ToUpperInvariant(),
            }, WriteOrigin.Backfill);
        }

        await _context.SaveChangesAsync();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task ResetPumpModeSpansAsync_AnnouncesEverySpanUpToTheBroadcastCapAndNoneBeyondIt(int beyond, bool named)
    {
        var (repository, changes) = AnnouncingRepository();
        var count = AuditedBulkDeleteExtensions.BroadcastMaterializationCap + beyond;
        await SeedKeyedSuspensionsAsync(repository, count);
        changes.Announced.Clear();

        var deleted = await repository.ResetPumpModeSpansAsync(BatchDay, WriteOrigin.Live);

        deleted.Should().Be(count);
        if (!named)
        {
            changes.Announced.Should().BeEmpty();
            return;
        }

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Deleted.Should().HaveCount(count);
    }

    [Fact]
    public async Task ReplaceBySourceAsync_AnnouncesTheSpansItWroteAsCreated()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-old"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.ReplaceBySourceAsync(
            "connector", [Span(StateSpanCategory.Override, "Custom", 9, "ov-new")], WriteOrigin.Backfill);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Backfill);
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-new");
    }

    [Fact]
    public async Task ReplaceBySourceAsync_AnnouncesOnlyTheSpansOfItsSourceAsDeleted()
    {
        var (repository, changes) = AnnouncingRepository();
        var other = Span(StateSpanCategory.Illness, "flu", 7, "ill-other");
        other.Source = "other";
        await repository.UpsertStateSpanAsync(other, WriteOrigin.Live);
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-old"), WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.ReplaceBySourceAsync("connector", [], WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Should().BeEmpty();
        change.Deleted.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-old");
    }

    [Fact]
    public async Task BulkRestoreAsync_AnnouncesTheRestoredSpansAsCreated()
    {
        var (repository, changes) = AnnouncingRepository();
        await repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-back-1"), WriteOrigin.Live);
        var rowId = await RowIdAsync("ov-back-1");
        await repository.DeleteStateSpanAsync("ov-back-1", WriteOrigin.Live);
        changes.Announced.Clear();

        await repository.BulkRestoreAsync([rowId], WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Created.Cast<StateSpan>().Should().ContainSingle().Which.OriginalId.Should().Be("ov-back-1");
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task A_connector_write_marks_the_span_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-origin"), origin);

        (await RowsForAsync("ov-origin")).Single().WrittenLive.Should().Be(marked);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task A_controller_edit_marks_the_span_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-edit"), WriteOrigin.Backfill);
        (await RowsForAsync("ov-edit")).Single().WrittenLive.Should().BeFalse();

        await _repository.UpdateStateSpanAsync(
            "ov-edit", Span(StateSpanCategory.Override, "Custom", 9, "ov-edit"), origin);

        (await RowsForAsync("ov-edit")).Single().WrittenLive.Should().Be(marked);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task A_batch_update_marks_the_span_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-batch"), WriteOrigin.Backfill);

        var edit = Span(StateSpanCategory.Override, "Custom", 9, "ov-batch");
        edit.Id = (await RowIdAsync("ov-batch")).ToString();

        await _repository.UpdateStateSpansAsync([edit], origin);

        (await RowsForAsync("ov-batch")).Single().WrittenLive.Should().Be(marked);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task An_upstream_rewrite_marks_the_span_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        await _repository.UpsertStateSpanAsync(Span(StateSpanCategory.Override, "Custom", 8, "ov-up"), WriteOrigin.Backfill);

        await _repository.RewriteFromUpstreamAsync(
            "connector", [Span(StateSpanCategory.Override, "Custom", 9, "ov-up")], origin);

        (await RowsForAsync("ov-up")).Single().WrittenLive.Should().Be(marked);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task A_replacement_by_source_marks_the_spans_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        await _repository.ReplaceBySourceAsync(
            "connector", [Span(StateSpanCategory.Override, "Custom", 8, "ov-replaced")], origin);

        (await RowsForAsync("ov-replaced")).Single().WrittenLive.Should().Be(marked);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task A_carry_of_a_refolded_suspension_marks_it_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        var key = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());
        await _repository.UpsertStateSpanAsync(
            Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), 8, key), WriteOrigin.Backfill);

        var carried = await _repository.CarryPumpModeSpansAsync(
            new Dictionary<string, DateTime> { [key] = BatchDay.AddYears(-1) }, origin);

        carried.Should().Be(1);
        (await RowsForAsync(key)).Single().WrittenLive.Should().Be(marked);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task Keeping_the_end_of_a_refolded_suspension_marks_it_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        var key = await SeedSuspensionThatLostItsEndAsync();

        var kept = await _repository.KeepPumpModeSpanEndsAsync(BatchDay.AddYears(-1), origin);

        kept.Should().Be(1);
        (await RowsForAsync(key)).Single(r => r.DeletedAt == null).WrittenLive.Should().Be(marked);
    }

    [Fact]
    public async Task KeepingTheEndOfAHiddenSuspension_IsAnnouncedAsHidden()
    {
        var key = await SeedSuspensionThatLostItsEndAsync();
        var hidden = (await RowsForAsync(key)).Single(r => r.DeletedAt == null).Id;
        await DuplicateGroups.LinkAsync(_context, RecordType.StateSpan, primary: null, hidden);
        var (repository, changes) = AnnouncingRepository();

        await repository.KeepPumpModeSpanEndsAsync(BatchDay.AddYears(-1), WriteOrigin.Live);

        var change = changes.Announced.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(hidden);
        change.Hidden.Should().Equal(hidden);
    }

    /// <summary>
    /// The deleted row started and ended an hour late, by a misdated pump clock. The rebuilt span carries its metadata, so
    /// it holds the mark of the old end until the end it keeps gives it another.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task KeepingTheEndOfARefoldedSuspension_KeepsWhetherItExpiredThere_AndItsNote(bool expired, bool moveWithStart)
    {
        var key = await SeedSuspensionThatLostItsEndAsync();
        var gone = await _context.StateSpans.IgnoreQueryFilters().SingleAsync(s => s.LegacyId == key && s.DeletedAt != null);
        (gone.StartTimestamp, gone.EndTimestamp) = (BatchDay.AddHours(9), BatchDay.AddHours(11));
        var marked = new StateSpan
        {
            EndTimestamp = gone.EndTimestamp,
            Metadata = new Dictionary<string, object> { ["note"] = "site change" },
        };
        if (expired)
            marked.MarkExpired();
        gone.MetadataJson = JsonSerializer.Serialize(marked.Metadata);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _repository.CarryPumpModeSpansAsync(
            new Dictionary<string, DateTime> { [key] = BatchDay.AddYears(-1) }, WriteOrigin.Backfill);

        await _repository.KeepPumpModeSpanEndsAsync(BatchDay.AddYears(-1), WriteOrigin.Backfill, moveWithStart: moveWithStart);

        var kept = StateSpanMapper.ToDomainModel((await RowsForAsync(key)).Single(r => r.DeletedAt == null));
        kept.EndTimestamp.Should().Be(BatchDay.AddHours(moveWithStart ? 10 : 11));
        kept.EndedByExpiry().Should().Be(expired);
        kept.Metadata.TryReadString("note").Should().Be("site change");
    }

    private static readonly DateTime SuspendArrived = BatchDay.AddHours(8).AddSeconds(30);

    [Fact]
    public async Task A_refolded_suspension_is_stored_with_the_arrival_and_metadata_of_the_one_it_replaces()
    {
        var key = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());
        await SeedReplacedAsync(key, SuspendArrived, deletedMinutesAgo: 1, """{"note":"site change"}""");
        var (repository, changes) = AnnouncingRepository();

        await repository.WriteRefoldedPumpModeSpansAsync([], [Suspension(key)], WriteOrigin.Backfill);

        var stored = (await RowsForAsync(key)).Single(r => r.DeletedAt == null);
        stored.CreatedAt.Should().Be(SuspendArrived);
        stored.MetadataJson.Should().Contain("site change");
        changes.Announced.SelectMany(c => c.Created).Should().ContainSingle("the span added is announced once");
    }

    /// <summary>The server that stored the record had a clock that is ahead, so the span is dated no later than its arrival.</summary>
    [Fact]
    public async Task A_refolded_suspension_of_a_record_dated_ahead_is_stored_with_the_metadata_of_the_one_it_replaces()
    {
        var key = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());
        await SeedReplacedAsync(key, SuspendArrived, deletedMinutesAgo: 1, """{"note":"site change"}""");
        var ahead = Suspension(key);
        ahead.CreatedAt = DateTime.UtcNow.AddDays(1);

        await _repository.WriteRefoldedPumpModeSpansAsync([], [ahead], WriteOrigin.Backfill);

        (await RowsForAsync(key)).Single(r => r.DeletedAt == null).MetadataJson.Should().Contain("site change");
    }

    /// <summary>
    /// What a fold ends, opens and carries is stored together: with a carry that fails, the suspension it ended stays
    /// open, so the fold run again finds what the first one did.
    /// </summary>
    [Fact]
    public async Task A_refold_whose_carry_fails_stores_nothing()
    {
        var ended = await _repository.UpsertStateSpanAsync(
            Suspension(PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid())), WriteOrigin.Backfill);
        ended.EndTimestamp = BatchDay.AddHours(9);
        var opened = Suspension(PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid()));
        opened.StartTimestamp = BatchDay.AddHours(10);
        await SeedReplacedAsync(opened.OriginalId!, SuspendArrived, deletedMinutesAgo: 1, "{");
        var (repository, changes) = AnnouncingRepository();

        var write = () => repository.WriteRefoldedPumpModeSpansAsync([ended], [opened], WriteOrigin.Backfill);

        await write.Should().ThrowAsync<System.Text.Json.JsonException>();
        (await RowsForAsync(ended.OriginalId!)).Single().EndTimestamp.Should().BeNull();
        (await RowsForAsync(opened.OriginalId!)).Should().OnlyContain(r => r.DeletedAt != null);
        changes.Announced.Should().BeEmpty();
    }

    /// <summary>A span dated when its record arrived was carried, so what it lacks of the replaced row, a person removed.</summary>
    [Fact]
    public async Task A_carried_suspension_a_person_removed_the_note_from_is_not_given_it_again()
    {
        var key = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());
        await SeedReplacedAsync(key, SuspendArrived, deletedMinutesAgo: 1, """{"note":"site change"}""");
        await _repository.UpsertStateSpanAsync(Suspension(key), WriteOrigin.Backfill);
        await _context.StateSpans.Where(s => s.LegacyId == key)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.CreatedAt, SuspendArrived));

        var carried = await _repository.CarryPumpModeSpansAsync(
            new Dictionary<string, DateTime> { [key] = SuspendArrived }, WriteOrigin.Backfill);

        carried.Should().Be(0);
        (await RowsForAsync(key)).Single(r => r.DeletedAt == null).MetadataJson.Should().BeNull();
    }

    /// <summary>
    /// The latest row replaced was opened after the reset and never carried, so the note is on the one before it. That
    /// one was carried, so what an older row held and it lacks, a person removed.
    /// </summary>
    [Fact]
    public async Task A_carry_reads_past_a_replaced_row_that_was_never_carried_to_the_one_that_was()
    {
        var key = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid());
        await SeedReplacedAsync(key, SuspendArrived, deletedMinutesAgo: 3, """{"removed":"by a person"}""");
        await SeedReplacedAsync(key, SuspendArrived, deletedMinutesAgo: 2, """{"note":"site change"}""");
        await SeedReplacedAsync(key, SuspendArrived.AddDays(1), deletedMinutesAgo: 1, metadata: null);
        await _repository.UpsertStateSpanAsync(Suspension(key), WriteOrigin.Backfill);

        var carried = await _repository.CarryPumpModeSpansAsync(
            new Dictionary<string, DateTime> { [key] = SuspendArrived }, WriteOrigin.Backfill);

        carried.Should().Be(1);
        var stored = (await RowsForAsync(key)).Single(r => r.DeletedAt == null);
        stored.CreatedAt.Should().Be(SuspendArrived);
        stored.MetadataJson.Should().Contain("site change").And.NotContain("removed");
    }

    /// <summary>
    /// A fold run again opens an open treatment suspension again. The stored row keeps what it holds, and a key the
    /// fold sets is the fold's.
    /// </summary>
    [Fact]
    public async Task A_suspension_refolded_over_its_stored_row_keeps_the_metadata_of_that_row()
    {
        var key = PumpSuspensionSpanKeys.OfDeviceEvent("tx-again");
        await SeedReplacedAsync(key, SuspendArrived, deletedMinutesAgo: 1, """{"note":"site change","side":"left","mark":"old"}""");
        await _repository.WriteRefoldedPumpModeSpansAsync([], [Suspension(key)], WriteOrigin.Backfill);
        await _context.StateSpans.Where(s => s.LegacyId == key)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.MetadataJson, """{"note":"changed","mark":"old"}"""));

        await _repository.WriteRefoldedPumpModeSpansAsync([], [Suspension(key)], WriteOrigin.Backfill);
        (await StoredMetadataAsync()).Should().BeEquivalentTo(new Dictionary<string, string> { ["note"] = "changed", ["mark"] = "old" });

        var marked = Suspension(key);
        marked.Metadata = new Dictionary<string, object> { ["mark"] = "new" };
        await _repository.WriteRefoldedPumpModeSpansAsync([], [marked], WriteOrigin.Backfill);
        (await StoredMetadataAsync()).Should().BeEquivalentTo(new Dictionary<string, string> { ["note"] = "changed", ["mark"] = "new" });

        async Task<Dictionary<string, string>> StoredMetadataAsync() =>
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                (await RowsForAsync(key)).Single(r => r.DeletedAt == null).MetadataJson!)!;
    }

    /// <summary>A commit that lands but reports failure: the span it added is linked, and announced as created.</summary>
    [Fact]
    public async Task A_refold_whose_commit_landed_but_reported_failure_links_and_announces_the_span_it_added()
    {
        var key = PumpSuspensionSpanKeys.OfDeviceEvent("tx-lost");
        await SeedReplacedAsync(key, SuspendArrived, deletedMinutesAgo: 1, """{"note":"site change"}""");
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        await using var retrying = new NocturneDbContext(TransactionFaultOptions.RetryingSqlite(_db.Connection, fault))
        {
            TenantId = TestTenantId,
        };
        var (repository, changes) = AnnouncingRepository(retrying);

        await repository.WriteRefoldedPumpModeSpansAsync([], [Suspension(key)], WriteOrigin.Backfill);

        fault.Fired.Should().BeTrue();
        var stored = (await RowsForAsync(key)).Single(r => r.DeletedAt == null);
        stored.CreatedAt.Should().Be(SuspendArrived);
        stored.MetadataJson.Should().Contain("site change");
        changes.Announced.SelectMany(c => c.Created).Should().ContainSingle();
        VerifyLinkedOnce();
    }

    [Fact]
    public async Task A_refold_whose_announcement_fails_has_linked_the_span_it_added()
    {
        var ended = await _repository.UpsertStateSpanAsync(
            Suspension(PumpSuspensionSpanKeys.OfDeviceEvent("tx-ended")), WriteOrigin.Backfill);
        ended.EndTimestamp = BatchDay.AddHours(9);
        var opened = Suspension(PumpSuspensionSpanKeys.OfDeviceEvent("tx-opened"));
        opened.StartTimestamp = BatchDay.AddHours(10);
        var publisher = new Mock<IRecordChangePublisher>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("a subscriber failed"));
        _mockDedup.Invocations.Clear();
        var repository = new StateSpanRepository(
            _context.AsFactory(), _mockDedup.Object, _auditContext, _logger.Object, publisher.Object);

        var write = () => repository.WriteRefoldedPumpModeSpansAsync([ended], [opened], WriteOrigin.Backfill);

        await write.Should().ThrowAsync<InvalidOperationException>();
        VerifyLinkedOnce();
    }

    private void VerifyLinkedOnce() => _mockDedup.Verify(
        d => d.DeduplicateBatchAsync(
            RecordType.StateSpan, It.Is<IReadOnlyList<DeduplicationInput>>(r => r.Count == 1), It.IsAny<CancellationToken>()),
        Times.Once);

    /// <summary>
    /// A row dated before the record arrived was opened by an earlier record under the same id, so its note is not this
    /// span's.
    /// </summary>
    [Fact]
    public async Task A_carry_does_not_read_a_replaced_row_dated_before_the_record_arrived()
    {
        var key = PumpSuspensionSpanKeys.OfDeviceEvent("tx-sent-again");
        await SeedReplacedAsync(key, SuspendArrived.AddDays(-1), deletedMinutesAgo: 2, """{"note":"of the earlier one"}""");
        await SeedReplacedAsync(key, SuspendArrived.AddDays(1), deletedMinutesAgo: 1, """{"side":"left"}""");
        await _repository.UpsertStateSpanAsync(Suspension(key), WriteOrigin.Backfill);

        await _repository.CarryPumpModeSpansAsync(new Dictionary<string, DateTime> { [key] = SuspendArrived }, WriteOrigin.Backfill);

        (await RowsForAsync(key)).Single(r => r.DeletedAt == null).MetadataJson
            .Should().Contain("left").And.NotContain("earlier");
    }

    /// <summary>An open suspension a fold opened from a record that arrived at <see cref="SuspendArrived"/>.</summary>
    private static StateSpan Suspension(string key)
    {
        var span = Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), 8, key);
        span.CreatedAt = SuspendArrived;
        return span;
    }

    /// <summary>A suspension the system deleted, which the store dated <paramref name="createdAt"/>.</summary>
    /// <remarks>Its date and metadata are set by statement: a save dates the row it adds, and audits the metadata.</remarks>
    private async Task SeedReplacedAsync(string key, DateTime createdAt, int deletedMinutesAgo, string? metadata)
    {
        var gone = SpanEntity(
            _context.TenantId, StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), BatchDay.AddHours(8), end: null);
        gone.LegacyId = key;
        gone.DeletedAt = DateTime.UtcNow.AddMinutes(-deletedMinutesAgo);
        _context.StateSpans.Add(gone);
        await _context.SaveChangesAsync();
        (await _context.StateSpans.IgnoreQueryFilters().Where(s => s.Id == gone.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.CreatedAt, createdAt)
                .SetProperty(s => s.MetadataJson, metadata))).Should().Be(1);
    }

    /// <summary>An open refolded suspension whose deleted row had an end.</summary>
    /// <returns>The key both rows hold.</returns>
    private async Task<string> SeedSuspensionThatLostItsEndAsync()
    {
        const string treatment = "tx-suspend";
        var key = PumpSuspensionSpanKeys.DeviceEventPrefix + treatment;
        _context.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = Guid.NewGuid(),
            TenantId = _context.TenantId,
            Timestamp = BatchDay.AddHours(8),
            SysUpdatedAt = BatchDay.AddHours(8),
            EventType = nameof(DeviceEventType.PumpSuspend),
            CorrelationId = Guid.NewGuid(),
            LegacyId = treatment,
        });
        await _repository.UpsertStateSpanAsync(
            Span(StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), 8, key), WriteOrigin.Backfill);
        var gone = SpanEntity(
            _context.TenantId, StateSpanCategory.PumpMode, nameof(PumpModeState.Suspended), BatchDay.AddHours(8), BatchDay.AddHours(9));
        gone.LegacyId = key;
        gone.DeletedAt = DateTime.UtcNow;
        _context.StateSpans.Add(gone);
        await _context.SaveChangesAsync();
        return key;
    }

    private sealed class OrderRecordingChanges(List<string> order) : IRecordChangePublisher
    {
        public Task PublishAsync(RecordsChanged batch, CancellationToken ct)
        {
            order.Add("reported");
            return Task.CompletedTask;
        }
    }
}
