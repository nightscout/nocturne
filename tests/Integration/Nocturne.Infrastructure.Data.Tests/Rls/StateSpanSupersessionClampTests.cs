using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A soft delete undoes the supersession it gave spans the deleting member's 24 hour clamp hides, as the
/// foreign key's <c>SetNull</c> reached them, and ends them at successors the clamp hides. A restore ends
/// hidden spans at the restored span again. An upsert judges a span's end against superseders and
/// successors the clamp hides.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class StateSpanSupersessionClampTests : IAsyncLifetime
{
    private readonly RlsCompletenessFixture _fx;
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public StateSpanSupersessionClampTests(RlsCompletenessFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(_fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task ClampedMemberDelete_ReopensAnOlderSpanTheClampHides()
    {
        var now = DateTime.UtcNow;
        var supersessor = Guid.NewGuid();
        var older = Guid.NewGuid();
        await SeedAsync(
            new StateSpanEntity
            {
                Id = older, Category = "TemporaryTarget", State = "older",
                StartTimestamp = now.AddDays(-5), EndTimestamp = now.AddDays(-3), SupersededById = supersessor,
            },
            new StateSpanEntity
            {
                Id = supersessor, Category = "TemporaryTarget", State = "open", StartTimestamp = now.AddDays(-3),
            });

        await DeleteAsClampedMemberAsync(supersessor);

        var reopened = await ReadAsync(older);
        reopened.EndTimestamp.Should().BeNull();
        reopened.SupersededById.Should().BeNull();
    }

    /// <summary>
    /// A later suspension, still running, ended both copies of a linked suspension, and the shown copy's resume
    /// ended that copy earlier, all over a day ago, so the clamp hides both copies. The release reopens the
    /// hidden copy, and the shown copy's end holds it at its stored end.
    /// </summary>
    [Fact]
    public async Task ClampedMemberDelete_OfARunningLaterSuspension_KeepsTheHiddenCopyEnded()
    {
        var now = DateTime.UtcNow;
        var later = Suspension("suspend-later", "uploader-c", now.AddDays(-2), null);
        var shown = Suspension("suspend-a", "uploader-a", now.AddDays(-3), now.AddDays(-2.5));
        var hidden = Suspension("suspend-b", "uploader-b", now.AddDays(-3), later.StartTimestamp);
        hidden.SupersededById = later.Id;
        await SeedAsync(later, shown, hidden);
        await LinkAsync(shown, hidden);

        await DeleteAsClampedMemberAsync(later.Id);

        var row = await ReadAsync(hidden.Id);
        row.EndTimestamp.Should().BeCloseTo(later.StartTimestamp, TimeSpan.FromMilliseconds(1));
        row.SupersededById.Should().BeNull();
    }

    /// <summary>
    /// The successor is a snapshot of the deleted treatment's own override, which did not end it, and
    /// ended over a day ago, so the clamp hides it as well as the span it now ends.
    /// </summary>
    [Fact]
    public async Task ClampedMemberDelete_EndsAHiddenReopenedSpanAtASuccessorTheClampHides()
    {
        var now = DateTime.UtcNow;
        var supersessor = Guid.NewGuid();
        var older = Guid.NewGuid();
        var snapshot = Guid.NewGuid();
        await SeedAsync(
            new StateSpanEntity
            {
                Id = older, Category = "Override", State = "Custom",
                StartTimestamp = now.AddDays(-5), EndTimestamp = now.AddDays(-3), SupersededById = supersessor,
                MetadataJson = Metadata(StateSpanMetadataExtensions.TreatmentsCollection, "reason", "P Party"),
            },
            new StateSpanEntity
            {
                Id = supersessor, Category = "Override", State = "Custom", StartTimestamp = now.AddDays(-3),
                MetadataJson = Metadata(StateSpanMetadataExtensions.TreatmentsCollection, "reason", "N Night"),
            },
            new StateSpanEntity
            {
                Id = snapshot, Category = "Override", State = "Custom",
                StartTimestamp = now.AddDays(-2), EndTimestamp = now.AddDays(-1.5),
                MetadataJson = Metadata(StateSpanMetadataExtensions.DeviceStatusCollection, "name", "Night"),
            });

        await DeleteAsClampedMemberAsync(supersessor);

        var ended = await ReadAsync(older);
        ended.EndTimestamp.Should().BeCloseTo(now.AddDays(-2), TimeSpan.FromMilliseconds(1));
        ended.SupersededById.Should().Be(snapshot);
    }

    /// <summary>
    /// The older span ends at a span that ended over a day ago, so the clamp hides it before the restore
    /// and after it.
    /// </summary>
    [Fact]
    public async Task ClampedMemberRestore_EndsAnOlderSpanTheClampHidesAtTheRestoredSpan()
    {
        var now = DateTime.UtcNow;
        var older = Guid.NewGuid();
        var restored = Guid.NewGuid();
        var later = Guid.NewGuid();
        await SeedAsync(
            new StateSpanEntity
            {
                Id = later, Category = "TemporaryTarget", State = "later",
                StartTimestamp = now.AddDays(-2), EndTimestamp = now.AddDays(-1.9),
            },
            new StateSpanEntity
            {
                Id = older, Category = "TemporaryTarget", State = "older",
                StartTimestamp = now.AddDays(-5), EndTimestamp = now.AddDays(-2), SupersededById = later,
            },
            new StateSpanEntity
            {
                Id = restored, Category = "TemporaryTarget", State = "restored",
                StartTimestamp = now.AddDays(-3), DeletedAt = now.AddHours(-1),
            });

        StateSpan answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = await ClampedRepository(scope).RestoreAsync(restored, WriteOrigin.Live);

        var ended = await ReadAsync(older);
        ended.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        ended.SupersededById.Should().Be(restored);
        answered.SupersededById.Should().Be(later.ToString());
        (await ReadAsync(restored)).SupersededById.Should().Be(later);
    }

    /// <summary>A re-sync of history sends the span with no end; both spans ended over a day ago.</summary>
    [Fact]
    public async Task ClampedWriterUpsert_OfAnOpenSpanTheClampHides_KeepsTheEndAHiddenSpanGave()
    {
        var now = DateTime.UtcNow;
        var older = Guid.NewGuid();
        var supersessor = Guid.NewGuid();
        await SeedAsync(
            Legacy(older, "tt-older", now.AddDays(-5), now.AddDays(-3), supersessor),
            Legacy(supersessor, "tt-supersessor", now.AddDays(-3), now.AddDays(-2.5), null));

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync([Sent("tt-older", now.AddDays(-5), null)], WriteOrigin.Live);

        var row = await ReadAsync(older);
        row.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        row.SupersededById.Should().Be(supersessor);
    }

    /// <summary>
    /// The batch moves the hidden span that ended the older one, so the older span is left open and ended
    /// after the save at the moved span, which the clamp still hides.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_ThatMovesAHiddenSupersessor_EndsTheOpenedSpanAtItsNewStart()
    {
        var now = DateTime.UtcNow;
        var older = Guid.NewGuid();
        var supersessor = Guid.NewGuid();
        await SeedAsync(
            Legacy(older, "tt-older", now.AddDays(-5), now.AddDays(-3), supersessor),
            Legacy(supersessor, "tt-supersessor", now.AddDays(-3), now.AddDays(-2), null));

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync(
            [
                Sent("tt-supersessor", now.AddDays(-2.5), now.AddDays(-2)),
                Sent("tt-older", now.AddDays(-5), null),
            ], WriteOrigin.Live);

        var row = await ReadAsync(older);
        row.EndTimestamp.Should().BeCloseTo(now.AddDays(-2.5), TimeSpan.FromMilliseconds(1));
        row.SupersededById.Should().Be(supersessor);
    }

    /// <summary>A backfill of an open span from five days ago; the span after it ended over two days ago.</summary>
    [Fact]
    public async Task ClampedWriterUpsert_OfAnOldOpenSpan_EndsItAtASuccessorTheClampHides()
    {
        var now = DateTime.UtcNow;
        var successor = Guid.NewGuid();
        await SeedAsync(Legacy(successor, "tt-successor", now.AddDays(-3), now.AddDays(-2.5), null));

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync([Sent("tt-backfill", now.AddDays(-5), null)], WriteOrigin.Live);

        await using var read = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        var row = await read.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "tt-backfill");
        row.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        row.SupersededById.Should().Be(successor);
    }

    /// <summary>
    /// A resume ended both copies of a linked suspension over a day ago, so the clamp hides both. The hidden
    /// copy's uploader then resyncs its suspend, open.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_OfAHiddenCopyOpenAgain_KeepsItsEnd_WhileTheShownCopyTheClampHidesIsEnded()
    {
        var (_, hidden) = await SeedSuspensionEndedADayAgoAsync();

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync([Resent(hidden)], WriteOrigin.Live);

        (await ReadAsync(hidden.Id)).EndTimestamp.Should().BeCloseTo(hidden.EndTimestamp!.Value, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>
    /// The shown copy's uploader resyncs its suspend, open. The hold reads the shown copy as the upload leaves
    /// it, not as the clamp hides it stored, ended.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_OfTheShownCopyOpenAgain_OpensIt()
    {
        var (shown, _) = await SeedSuspensionEndedADayAgoAsync();

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync([Resent(shown)], WriteOrigin.Live);

        (await ReadAsync(shown.Id)).EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// One batch ends the shown copy and sends the hidden copy, ended before the clamp's window, open again. The
    /// hidden copy takes the shown copy's end, as it does for a writer the clamp does not narrow.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_EndingTheShownCopyAndOpeningTheHiddenCopy_EndsThemTogether()
    {
        var (shown, hidden) = await SeedSuspensionEndedADayAgoAsync(shownOpen: true);
        var resumedAt = DateTime.UtcNow.AddHours(-1);
        var resumed = Resent(shown);
        resumed.EndTimestamp = resumedAt;

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync([resumed, Resent(hidden)], WriteOrigin.Live);

        (await ReadAsync(hidden.Id)).EndTimestamp.Should().BeCloseTo(resumedAt, TimeSpan.FromMilliseconds(1));
    }

    private async Task<(StateSpanEntity Shown, StateSpanEntity Hidden)> SeedSuspensionEndedADayAgoAsync(
        bool shownOpen = false)
    {
        var now = DateTime.UtcNow;
        var shown = Suspension("suspend-a", "uploader-a", now.AddDays(-2), shownOpen ? null : now.AddHours(-25));
        var hidden = Suspension("suspend-b", "uploader-b", now.AddDays(-2), now.AddHours(-25));
        await SeedAsync(shown, hidden);
        await LinkAsync(shown, hidden);
        return (shown, hidden);
    }

    private async Task LinkAsync(StateSpanEntity shown, StateSpanEntity hidden)
    {
        var canonical = Guid.CreateVersion7();
        await using var seed = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        seed.LinkedRecords.AddRange(Link(canonical, shown, isPrimary: true), Link(canonical, hidden, isPrimary: false));
        await seed.SaveChangesAsync();
        await seed.StateSpans.Where(s => s.Id == hidden.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsDuplicate, true));
        (await seed.StateSpans.AsNoTracking().Where(s => s.IsDuplicate).Select(s => s.Id).ToListAsync())
            .Should().Equal(hidden.Id);
    }

    private static StateSpan Resent(StateSpanEntity copy) => new()
    {
        OriginalId = copy.LegacyId,
        Source = copy.Source,
        Category = StateSpanCategory.PumpMode,
        State = nameof(PumpModeState.Suspended),
        StartTimestamp = copy.StartTimestamp,
    };

    private static StateSpanEntity Suspension(string legacyId, string source, DateTime start, DateTime? end) => new()
    {
        Id = Guid.CreateVersion7(),
        LegacyId = legacyId,
        Source = source,
        Category = nameof(StateSpanCategory.PumpMode),
        State = nameof(PumpModeState.Suspended),
        StartTimestamp = start,
        EndTimestamp = end,
    };

    private static LinkedRecordEntity Link(Guid canonicalId, StateSpanEntity span, bool isPrimary) => new()
    {
        Id = Guid.CreateVersion7(),
        CanonicalId = canonicalId,
        RecordType = RecordTypeKeys.Key(RecordType.StateSpan),
        RecordId = span.Id,
        SourceTimestamp = span.StartTimestamp.ToMills(),
        DataSource = span.Source!,
        IsPrimary = isPrimary,
    };

    private static StateSpanEntity Legacy(Guid id, string legacyId, DateTime start, DateTime? end, Guid? supersededBy) => new()
    {
        Id = id, LegacyId = legacyId, Source = "connector", Category = "TemporaryTarget", State = "Custom",
        StartTimestamp = start, EndTimestamp = end, SupersededById = supersededBy,
    };

    private static StateSpan Sent(string originalId, DateTime start, DateTime? end) => new()
    {
        OriginalId = originalId, Source = "connector", Category = StateSpanCategory.TemporaryTarget, State = "Custom",
        StartTimestamp = start, EndTimestamp = end,
    };

    private static string Metadata(string collection, string nameKey, string name) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = collection,
            [nameKey] = name,
        });

    private async Task SeedAsync(params StateSpanEntity[] spans)
    {
        await using var seed = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        seed.StateSpans.AddRange(spans);
        await seed.SaveChangesAsync();
    }

    private async Task DeleteAsClampedMemberAsync(Guid id)
    {
        await using var scope = _provider.CreateAsyncScope();
        (await ClampedRepository(scope).DeleteStateSpanAsync(id.ToString(), WriteOrigin.Live)).Should().NotBeEmpty();
    }

    private StateSpanRepository ClampedRepository(AsyncServiceScope scope)
    {
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        return new StateSpanRepository(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<StateSpanRepository>.Instance);
    }

    private async Task<StateSpanEntity> ReadAsync(Guid id)
    {
        await using var read = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        return await read.StateSpans.AsNoTracking().SingleAsync(s => s.Id == id);
    }
}
