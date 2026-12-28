using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A soft delete undoes the supersession it gave spans the deleting member's 24 hour clamp hides, as the
/// foreign key's <c>SetNull</c> reached them, and ends them at successors the clamp hides. A restore ends
/// hidden spans at the restored span again. An upsert judges a span's end against superseders and
/// successors the clamp hides. Every writer settles the spans it writes alike (<see cref="StateSpanSettlement"/>).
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
                Id = older,
                Category = "TemporaryTarget",
                State = "older",
                StartTimestamp = now.AddDays(-5),
                EndTimestamp = now.AddDays(-3),
                SupersededById = supersessor,
            },
            new StateSpanEntity
            {
                Id = supersessor,
                Category = "TemporaryTarget",
                State = "open",
                StartTimestamp = now.AddDays(-3),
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
                Id = older,
                Category = "Override",
                State = "Custom",
                StartTimestamp = now.AddDays(-5),
                EndTimestamp = now.AddDays(-3),
                SupersededById = supersessor,
                MetadataJson = Metadata(StateSpanMetadataExtensions.TreatmentsCollection, "reason", "P Party"),
            },
            new StateSpanEntity
            {
                Id = supersessor,
                Category = "Override",
                State = "Custom",
                StartTimestamp = now.AddDays(-3),
                MetadataJson = Metadata(StateSpanMetadataExtensions.TreatmentsCollection, "reason", "N Night"),
            },
            new StateSpanEntity
            {
                Id = snapshot,
                Category = "Override",
                State = "Custom",
                StartTimestamp = now.AddDays(-2),
                EndTimestamp = now.AddDays(-1.5),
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
                Id = later,
                Category = "TemporaryTarget",
                State = "later",
                StartTimestamp = now.AddDays(-2),
                EndTimestamp = now.AddDays(-1.9),
            },
            new StateSpanEntity
            {
                Id = older,
                Category = "TemporaryTarget",
                State = "older",
                StartTimestamp = now.AddDays(-5),
                EndTimestamp = now.AddDays(-2),
                SupersededById = later,
            },
            new StateSpanEntity
            {
                Id = restored,
                Category = "TemporaryTarget",
                State = "restored",
                StartTimestamp = now.AddDays(-3),
                DeletedAt = now.AddHours(-1),
            });

        var announced = new List<StateSpan>();
        StateSpan answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = await ClampedRepository(scope, Publisher(announced)).RestoreAsync(restored, WriteOrigin.Live);

        var ended = await ReadAsync(older);
        ended.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        ended.SupersededById.Should().Be(restored);
        answered.EndTimestamp.Should().BeNull();
        answered.SupersededById.Should().BeNull();
        announced.Should().ContainSingle().Which.Should().BeEquivalentTo(answered);
        (await ReadAsync(restored)).SupersededById.Should().Be(later);
    }

    /// <summary>The span that ends the restored one still runs, so the member can read it.</summary>
    [Fact]
    public async Task ClampedMemberRestore_IsAnsweredTheEndASpanItCanReadGave()
    {
        var now = DateTime.UtcNow;
        var later = Guid.NewGuid();
        var restored = Legacy(Guid.NewGuid(), "tt-restored", now.AddDays(-3), null, null);
        restored.DeletedAt = now.AddHours(-1);
        await SeedAsync(Legacy(later, "tt-later", now.AddDays(-2), null, null), restored);

        var announced = new List<StateSpan>();
        StateSpan answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = await ClampedRepository(scope, Publisher(announced)).RestoreAsync(restored.Id, WriteOrigin.Live);

        answered.EndTimestamp.Should().BeCloseTo(now.AddDays(-2), TimeSpan.FromMilliseconds(1));
        answered.SupersededById.Should().Be(later.ToString());
        announced.Should().ContainSingle().Which.Should().BeEquivalentTo(answered);
    }

    /// <summary>The restored span's end is its own: the deleted span it still names starts elsewhere.</summary>
    [Fact]
    public async Task ClampedMemberRestore_OfASpanThatNamesADeletedOne_IsAnsweredItsOwnEnd()
    {
        var now = DateTime.UtcNow;
        var deleted = Legacy(Guid.NewGuid(), "tt-deleted", now.AddDays(-3), now.AddDays(-2.5), null);
        var restored = Legacy(Guid.NewGuid(), "tt-restored", now.AddDays(-5), now.AddHours(-2), deleted.Id);
        deleted.DeletedAt = restored.DeletedAt = now.AddHours(-1);
        await SeedAsync(deleted, restored);

        StateSpan answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = await ClampedRepository(scope).RestoreAsync(restored.Id, WriteOrigin.Live);

        answered.EndTimestamp.Should().BeCloseTo(now.AddHours(-2), TimeSpan.FromMilliseconds(1));
        answered.SupersededById.Should().Be(deleted.Id.ToString());
    }

    /// <summary>The clamped member is answered the pointer of the span it can read, and not of the one it cannot.</summary>
    [Fact]
    public async Task ClampedMemberBulkRestore_IsAnsweredOnlyTheEndsItCanRead()
    {
        var now = DateTime.UtcNow;
        var hidden = Guid.NewGuid();
        var visible = Guid.NewGuid();
        var behindHidden = Legacy(Guid.NewGuid(), "tt-behind-hidden", now.AddDays(-3), null, null);
        var behindVisible = Legacy(Guid.NewGuid(), "tt-behind-visible", now.AddDays(-1.8), null, null);
        behindHidden.DeletedAt = behindVisible.DeletedAt = now.AddHours(-1);
        await SeedAsync(
            Legacy(hidden, "tt-hidden", now.AddDays(-2), now.AddDays(-1.9), null),
            Legacy(visible, "tt-visible", now.AddHours(-3), null, null),
            behindHidden, behindVisible);

        BulkRestoreResult<StateSpan> answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = await ClampedRepository(scope).BulkRestoreAsync([behindHidden.Id, behindVisible.Id], WriteOrigin.Live);

        var spans = answered.Restored.ToDictionary(s => s.OriginalId!);
        spans["tt-behind-hidden"].EndTimestamp.Should().BeNull();
        spans["tt-behind-hidden"].SupersededById.Should().BeNull();
        spans["tt-behind-visible"].EndTimestamp.Should().BeCloseTo(now.AddHours(-3), TimeSpan.FromMilliseconds(1));
        spans["tt-behind-visible"].SupersededById.Should().Be(visible.ToString());
        (await ReadAsync(behindHidden.Id)).SupersededById.Should().Be(hidden);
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

    /// <summary>
    /// A backfill of an open span from five days ago; the span after it ended over two days ago. The writer is
    /// answered its own span, without the start and id of the one it cannot read.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_OfAnOldOpenSpan_EndsItAtASuccessorTheClampHides()
    {
        var now = DateTime.UtcNow;
        var successor = Guid.NewGuid();
        await SeedAsync(Legacy(successor, "tt-successor", now.AddDays(-3), now.AddDays(-2.5), null));

        var announced = new List<StateSpan>();
        StateSpan answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = (await ClampedRepository(scope, Publisher(announced)).BulkUpsertAsync(
                [Sent("tt-backfill", now.AddDays(-5), null)], WriteOrigin.Live)).Single().Span;

        await using var read = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        var row = await read.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "tt-backfill");
        row.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        row.SupersededById.Should().Be(successor);
        answered.Id.Should().Be("tt-backfill");
        answered.EndTimestamp.Should().BeNull();
        answered.SupersededById.Should().BeNull();
        announced.Should().ContainSingle().Which.Should().BeEquivalentTo(answered);
    }

    /// <summary>
    /// The span that ends the backfill still runs, so the writer can read it, though the clamp hides the backfill
    /// once it has ended.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_OfAnOldOpenSpan_IsAnsweredTheEndASpanItCanReadGave()
    {
        var now = DateTime.UtcNow;
        var successor = Guid.NewGuid();
        await SeedAsync(Legacy(successor, "tt-successor", now.AddDays(-3), null, null));

        var announced = new List<StateSpan>();
        StateSpan answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = (await ClampedRepository(scope, Publisher(announced)).BulkUpsertAsync(
                [Sent("tt-backfill", now.AddDays(-5), null)], WriteOrigin.Live)).Single().Span;

        answered.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        answered.SupersededById.Should().Be(successor.ToString());
        announced.Should().ContainSingle().Which.Should().BeEquivalentTo(answered);
    }

    /// <summary>The fold changes only the metadata of an open span that stood beside a later one the clamp hides.</summary>
    [Fact]
    public async Task ClampedWriterFold_OfAnOpenSpanBehindAHiddenOne_IsAnsweredTheEndItSent()
    {
        var now = DateTime.UtcNow;
        var hidden = Guid.NewGuid();
        var open = Guid.NewGuid();
        await SeedAsync(
            Legacy(hidden, "tt-hidden", now.AddDays(-3), now.AddDays(-2.5), null),
            Legacy(open, "tt-open", now.AddDays(-5), null, null));
        var sent = Sent("tt-open", now.AddDays(-5), null);
        sent.Id = "tt-open";
        sent.Metadata = new Dictionary<string, object> { ["reason"] = "changed" };

        var announced = new List<StateSpan>();
        StateSpan? answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = (await ClampedRepository(scope, Publisher(announced)).UpdateStateSpansAsync([sent], WriteOrigin.Live)).Single();

        answered!.Id.Should().Be("tt-open");
        answered.EndTimestamp.Should().BeNull();
        answered.SupersededById.Should().BeNull();
        var published = announced.Should().ContainSingle().Subject;
        published.EndTimestamp.Should().BeNull();
        published.SupersededById.Should().BeNull();
        var row = await ReadAsync(open);
        row.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        row.SupersededById.Should().Be(hidden);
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
    /// it, not as the clamp hides it stored, ended, so the write would open a row the clamp hides.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_OfTheShownCopyOpenAgain_IsRefused()
    {
        var (shown, _) = await SeedSuspensionEndedADayAgoAsync();

        await using (var scope = _provider.CreateAsyncScope())
        {
            var write = () => ClampedRepository(scope).BulkUpsertAsync([Resent(shown)], WriteOrigin.Live);
            await write.Should().ThrowAsync<HistoryClampRefusalException>();
        }

        (await ReadAsync(shown.Id)).EndTimestamp.Should().BeCloseTo(shown.EndTimestamp!.Value, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>
    /// One batch ends the shown copy and sends the hidden copy, ended before the clamp's window, open again. The
    /// hidden copy takes the shown copy's end, as it does for a writer the clamp does not narrow. That end is
    /// before the window too, so the hidden copy stays out of it.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_EndingTheShownCopyAndOpeningTheHiddenCopy_EndsThemTogether()
    {
        var (shown, hidden) = await SeedSuspensionEndedADayAgoAsync(shownOpen: true);
        var resumedAt = DateTime.UtcNow.AddHours(-24.5);
        var resumed = Resent(shown);
        resumed.EndTimestamp = resumedAt;

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync([resumed, Resent(hidden)], WriteOrigin.Live);

        (await ReadAsync(hidden.Id)).EndTimestamp.Should().BeCloseTo(resumedAt, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>
    /// The shown copy ends inside the window, which would bring the hidden copy into it. The batch is refused,
    /// and the shown copy's end is written when it is sent alone.
    /// </summary>
    [Fact]
    public async Task ClampedWriterUpsert_EndingTheShownCopyInTheWindowAndOpeningTheHiddenCopy_IsRefused_AndTheShownCopyEndsAlone()
    {
        var (shown, hidden) = await SeedSuspensionEndedADayAgoAsync(shownOpen: true);
        var resumedAt = DateTime.UtcNow.AddHours(-1);
        var resumed = Resent(shown);
        resumed.EndTimestamp = resumedAt;

        await using (var scope = _provider.CreateAsyncScope())
        {
            var write = () => ClampedRepository(scope).BulkUpsertAsync([resumed, Resent(hidden)], WriteOrigin.Live);
            await write.Should().ThrowAsync<HistoryClampRefusalException>();
        }

        (await ReadAsync(shown.Id)).EndTimestamp.Should().BeNull();

        await using (var scope = _provider.CreateAsyncScope())
            await ClampedRepository(scope).BulkUpsertAsync([resumed], WriteOrigin.Live);

        (await ReadAsync(shown.Id)).EndTimestamp.Should().BeCloseTo(resumedAt, TimeSpan.FromMilliseconds(1));
        (await ReadAsync(hidden.Id)).EndTimestamp.Should().BeCloseTo(hidden.EndTimestamp!.Value, TimeSpan.FromMilliseconds(1));
    }

    public enum Writer
    {
        Upsert,
        Fold,
        Rewrite,
        Edit,
    }

    /// <summary>A stored span: its times in hours, and the span that ended it.</summary>
    private sealed record Stored(
        string Key, double Start, double? End = null, string? By = null,
        string Category = "TemporaryTarget", string State = "Custom", bool Deleted = false);

    /// <summary>What a writer sends: a span's new start, end, category and state.</summary>
    private sealed record Written(
        string Key, double Start, double? End = null,
        StateSpanCategory Category = StateSpanCategory.TemporaryTarget, string State = "Custom");

    private sealed record SettleCase(
        Stored[] Seeded, Written[] Sent, Dictionary<string, (double? End, string? By)> Expected,
        string? CopyOfA = null);

    private const string PumpMode = nameof(StateSpanCategory.PumpMode);

    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Dictionary<string, SettleCase> SettleCases = new()
    {
        ["a superseder moves later"] = new(
            [new("a", 8, 10, "b"), new("b", 10)],
            [new("b", 11)],
            new() { ["a"] = (11, "b"), ["b"] = (null, null) }),
        ["a superseder moves before the span it ended"] = new(
            [new("a", 8, 10, "b"), new("b", 10)],
            [new("b", 7)],
            new() { ["a"] = (null, null), ["b"] = (8, "a") }),
        ["a superseder moves past the span that ended it"] = new(
            [new("a", 8, 10, "b"), new("b", 10, 12, "c"), new("c", 12)],
            [new("b", 13)],
            new() { ["a"] = (12, "c"), ["b"] = (null, null), ["c"] = (13, "b") }),
        ["an end its writer gave stays"] = new(
            [new("a", 8, 10), new("b", 10)],
            [new("b", 11)],
            new() { ["a"] = (10, null), ["b"] = (null, null) }),
        ["a superseder moves to another category"] = new(
            [new("a", 8, 10, "b"), new("b", 10)],
            [new("b", 10, Category: StateSpanCategory.Override)],
            new() { ["a"] = (null, null), ["b"] = (null, null) }),
        ["a chain moves by one offset"] = new(
            [new("a", 8, 10, "b"), new("b", 10, 12, "c"), new("c", 12)],
            [new("a", 9), new("b", 11), new("c", 13)],
            new() { ["a"] = (11, "b"), ["b"] = (13, "c"), ["c"] = (null, null) }),
        ["a chain moves by one offset, latest first"] = new(
            [new("a", 8, 10, "b"), new("b", 10, 12, "c"), new("c", 12)],
            [new("c", 13), new("b", 11), new("a", 9)],
            new() { ["a"] = (11, "b"), ["b"] = (13, "c"), ["c"] = (null, null) }),
        ["a deleted span is no successor, and loses the end its superseder gave it"] = new(
            [
                new("a", 8, 10, "b"), new("b", 10),
                new("deleted-ended", 7, 10, "b", Deleted: true), new("deleted-open", 9, Deleted: true),
            ],
            [new("b", 11)],
            new()
            {
                ["a"] = (11, "b"),
                ["b"] = (null, null),
                ["deleted-ended"] = (null, null),
                ["deleted-open"] = (null, null),
            }),
        ["both copies of one event follow the superseder"] = new(
            [new("a", 8, 10, "b"), new("a-copy", 8, 10, "b"), new("b", 10)],
            [new("b", 11)],
            new() { ["a"] = (11, "b"), ["a-copy"] = (11, "b"), ["b"] = (null, null) },
            CopyOfA: "a-copy"),
        ["a loop mode moves on its own line"] = new(
            [
                new("a", 8, 10, "b", PumpMode, "Automatic"), new("b", 10, Category: PumpMode, State: "Manual"),
                new("suspended", 9, Category: PumpMode, State: "Suspended"),
            ],
            [new("b", 11, Category: StateSpanCategory.PumpMode, State: "Manual")],
            new() { ["a"] = (11, "b"), ["b"] = (null, null), ["suspended"] = (null, null) }),
        ["a loop mode becomes a suspension"] = new(
            [new("a", 8, 10, "b", PumpMode, "Automatic"), new("b", 10, Category: PumpMode, State: "Manual")],
            [new("b", 10, Category: StateSpanCategory.PumpMode, State: "Suspended")],
            new() { ["a"] = (null, null), ["b"] = (null, null) }),
        ["a loop mode ends at its own start"] = new(
            [new("a", 8, 10, "b", PumpMode, "Automatic"), new("b", 10, Category: PumpMode, State: "Manual")],
            [new("b", 10, 10, StateSpanCategory.PumpMode, "Manual")],
            new() { ["a"] = (null, null), ["b"] = (10, null) }),
        ["a loop mode of zero length is given an end"] = new(
            [new("a", 8, Category: PumpMode, State: "Automatic"), new("b", 10, 10, Category: PumpMode, State: "Manual")],
            [new("b", 10, 12, StateSpanCategory.PumpMode, "Manual")],
            new() { ["a"] = (10, "b"), ["b"] = (12, null) }),
    };

    /// <summary>
    /// Every case by every writer. The upstream rewrite writes no pump mode, and a fold hands back the category it read
    /// (<see cref="StateSpanRepository.UpdateStateSpansAsync"/>).
    /// </summary>
    public static TheoryData<string, Writer> SettleCasesByWriter()
    {
        var data = new TheoryData<string, Writer>();
        foreach (var (name, settle) in SettleCases)
        {
            foreach (var writer in Enum.GetValues<Writer>())
            {
                var written = writer switch
                {
                    Writer.Rewrite => settle.Sent.All(s => s.Category != StateSpanCategory.PumpMode),
                    Writer.Fold => settle.Sent.All(s =>
                        settle.Seeded.Single(row => row.Key == s.Key).Category == s.Category.ToString()),
                    _ => true,
                };
                if (written)
                    data.Add(name, writer);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SettleCasesByWriter))]
    public async Task EveryWriter_SettlesTheNeighboursOfTheSpansItWrites_Alike(string name, Writer writer)
    {
        var settle = SettleCases[name];
        await SeedCaseAsync(settle);

        await WriteAsync(writer, [.. settle.Sent.Select(s => Sent(s))]);

        (await OutcomeAsync()).Should().BeEquivalentTo(
            settle.Expected.ToDictionary(e => e.Key, e => (At(e.Value.End), e.Value.By)));
    }

    /// <summary>A redate sends each span's end moved by the offset too, which makes the ends the fold's own.</summary>
    [Fact]
    public async Task ARedateOfAChainWithItsEnds_MovesEveryEnd_AndALaterMoveLeavesThem()
    {
        await SeedCaseAsync(SettleCases["a chain moves by one offset"]);

        await WriteAsync(Writer.Fold, Sent(new("a", 9, 11)), Sent(new("b", 11, 13)), Sent(new("c", 13)));
        (await OutcomeAsync()).Should().BeEquivalentTo(new Dictionary<string, (DateTime?, string?)>
        {
            ["a"] = (At(11), null),
            ["b"] = (At(13), null),
            ["c"] = (null, null),
        });

        await WriteAsync(Writer.Edit, Sent(new("b", 12, 13)));
        (await OutcomeAsync()).Should().BeEquivalentTo(new Dictionary<string, (DateTime?, string?)>
        {
            ["a"] = (At(11), null),
            ["b"] = (At(13), null),
            ["c"] = (null, null),
        });
    }

    /// <summary>The v4 edit sends the stored end of a span whose end it does not change.</summary>
    [Fact]
    public async Task AnEditThatHandsBackASupersededEnd_OpensItPastItsSuperseder_AndKeepsItInAnotherCategory()
    {
        await SeedCaseAsync(SettleCases["a superseder moves past the span that ended it"]);

        await WriteAsync(Writer.Edit, Sent(new("b", 13, 12)));
        (await OutcomeAsync()).Should().BeEquivalentTo(new Dictionary<string, (DateTime?, string?)>
        {
            ["a"] = (At(12), "c"),
            ["b"] = (null, null),
            ["c"] = (At(13), "b"),
        });

        await WriteAsync(Writer.Edit, Sent(new("a", 8, 12, StateSpanCategory.Exercise)));
        (await OutcomeAsync())["a"].Should().Be((At(12), (string?)null));
    }

    [Fact]
    public async Task AnEditedEnd_DoesNotMoveWithTheSpanThatEndedIt()
    {
        await SeedCaseAsync(SettleCases["a superseder moves later"]);
        await WriteAsync(Writer.Edit, Sent(new("a", 8, 9.5)));

        await WriteAsync(Writer.Edit, Sent(new("b", 11)));

        (await OutcomeAsync())["a"].Should().Be((At(9.5), (string?)null));
    }

    /// <summary>
    /// The settle ends the edited span at one that ended over two days ago, whose start the clamped editor
    /// cannot read.
    /// </summary>
    [Fact]
    public async Task ClampedMemberEdit_SettledBehindAHiddenSpan_IsAnsweredTheEndItSent()
    {
        var now = DateTime.UtcNow;
        var hidden = Guid.NewGuid();
        var edited = Guid.NewGuid();
        await SeedAsync(
            Legacy(hidden, "tt-hidden", now.AddDays(-3), now.AddDays(-2.5), null),
            Legacy(edited, "tt-edited", now.AddHours(-2), null, null));

        StateSpan? answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = await ClampedRepository(scope).UpdateStateSpanAsync(
                "tt-edited", Sent("tt-edited", now.AddDays(-5), null), WriteOrigin.Live);

        answered!.EndTimestamp.Should().BeNull();
        answered.SupersededById.Should().BeNull();
        var row = await ReadAsync(edited);
        row.EndTimestamp.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        row.SupersededById.Should().Be(hidden);
    }

    [Fact]
    public async Task ClampedMemberEdit_ThatWouldEndBeforeItStarts_IsRefusedWithTheEndItCanRead_AndStoresNothing()
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var edited = Guid.NewGuid();
        await SeedAsync(Legacy(edited, "tt-edited", now.AddHours(-5), now.AddHours(-4), null));
        var announced = new List<StateSpan>();

        await using (var scope = _provider.CreateAsyncScope())
        {
            var repository = ClampedRepository(scope, Publisher(announced));
            var edit = () => repository.UpdateStateSpanAsync(
                "tt-edited", Sent("tt-edited", now.AddHours(-3), now.AddHours(-4)), WriteOrigin.Live);
            var refused = (await edit.Should().ThrowAsync<StateSpanEndsBeforeStartException>()).Which;
            (refused.Start, refused.End).Should().Be((now.AddHours(-3), now.AddHours(-4)));
        }

        announced.Should().BeEmpty();
        var row = await ReadAsync(edited);
        (row.StartTimestamp, row.EndTimestamp).Should().Be((now.AddHours(-5), (DateTime?)now.AddHours(-4)));
    }

    /// <summary>
    /// The span that ended the edited one was stored ending days before it starts, so the clamp hides it though
    /// its start is recent. The edit cannot tell whose the end is, so it opens the span. A second such span may
    /// then end it, and the editor is answered neither that end nor the one before the new start.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClampedMemberEdit_PastAnEndAHiddenSpanGave_OpensTheSpan(bool followed)
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var hidden = Guid.NewGuid();
        var edited = Guid.NewGuid();
        await DeleteUnkeyedSpansAsync();
        await SeedAsync(
            Legacy(hidden, "tt-hidden", now.AddHours(-4), now.AddDays(-3), null),
            Legacy(edited, "tt-edited", now.AddHours(-5), now.AddHours(-4), hidden));
        var follower = Guid.NewGuid();
        if (followed)
            await SeedAsync(Legacy(follower, "tt-follower", now.AddHours(-2), now.AddDays(-3), null));
        var announced = new List<StateSpan>();

        StateSpan? answered;
        await using (var scope = _provider.CreateAsyncScope())
            answered = await ClampedRepository(scope, Publisher(announced)).UpdateStateSpanAsync(
                "tt-edited", Sent("tt-edited", now.AddHours(-3), now.AddHours(-4)), WriteOrigin.Live);

        var row = await ReadAsync(edited);
        row.StartTimestamp.Should().Be(now.AddHours(-3));
        row.EndTimestamp.Should().Be(followed ? (DateTime?)now.AddHours(-2) : null);
        row.SupersededById.Should().Be(followed ? (Guid?)follower : null);
        foreach (var span in announced.Append(answered!))
        {
            span.StartTimestamp.Should().Be(now.AddHours(-3));
            span.EndTimestamp.Should().BeNull();
            span.SupersededById.Should().BeNull();
        }
        announced.Should().ContainSingle();
    }

    /// <summary>
    /// Nothing ends an exercise, so it is not opened. The end the refusal names is the one the editor sent, which
    /// a read of the span gives it.
    /// </summary>
    [Fact]
    public async Task ClampedMemberEdit_PastAnEndAHiddenSpanGave_IntoACategoryNothingSupersedes_IsRefused()
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var hidden = Guid.NewGuid();
        var edited = Guid.NewGuid();
        await SeedAsync(
            Legacy(hidden, "tt-hidden", now.AddHours(-4), now.AddDays(-3), null),
            Legacy(edited, "tt-edited", now.AddHours(-5), now.AddHours(-4), hidden));

        await using (var scope = _provider.CreateAsyncScope())
        {
            var repository = ClampedRepository(scope);
            var end = (await repository.GetStateSpanByIdAsync("tt-edited"))!.EndTimestamp;
            var sent = Sent("tt-edited", now.AddHours(-3), end);
            sent.Category = StateSpanCategory.Exercise;
            var edit = () => repository.UpdateStateSpanAsync("tt-edited", sent, WriteOrigin.Live);
            (await edit.Should().ThrowAsync<StateSpanEndsBeforeStartException>()).Which.End.Should().Be(end!.Value);
        }

        var row = await ReadAsync(edited);
        row.Category.Should().Be("TemporaryTarget");
        row.StartTimestamp.Should().Be(now.AddHours(-5));
        row.SupersededById.Should().Be(hidden);
    }

    /// <summary>
    /// The neighbour ends where the moved span now starts. A clamped writer is given it only when that end is
    /// inside the clamp's window, and an unclamped one always.
    /// </summary>
    [Theory]
    [InlineData(true, -48, false)]
    [InlineData(true, -2, true)]
    [InlineData(false, -48, true)]
    public async Task TheSettle_ReturnsTheNeighboursItsWriterCanRead(bool clamped, int movedToHours, bool returned)
    {
        var now = DateTime.UtcNow;
        var older = Guid.NewGuid();
        var superseder = Guid.NewGuid();
        await SeedAsync(
            Legacy(older, "tt-older", now.AddDays(-5), now.AddDays(-3), superseder),
            Legacy(superseder, "tt-superseder", now.AddDays(-3), null, null));

        await using var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        if (clamped)
            scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        await using var ctx = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        var row = await ctx.StateSpans.SingleAsync(s => s.Id == superseder);
        var settlement = new StateSpanSettlement(ctx, [row], new Dictionary<Guid, StateSpanEntity>());
        row.StartTimestamp = now.AddHours(movedToHours);
        settlement.Take(row, Sent("tt-superseder", row.StartTimestamp, null), SpanEndBy.Person);

        var neighbours = await settlement.SaveAsync(CancellationToken.None);

        neighbours.Select(s => s.Id).Should().Equal(returned ? [older] : Array.Empty<Guid>());
        (await ReadAsync(older)).EndTimestamp.Should().BeCloseTo(now.AddHours(movedToHours), TimeSpan.FromMilliseconds(1));
    }

    /// <summary>
    /// An open span the clamp shows is sent again with an end from before the window. PostgreSQL checks the row an
    /// update leaves against the read policy, which no longer shows it.
    /// </summary>
    [Theory]
    [InlineData(Writer.Upsert)]
    [InlineData(Writer.Fold)]
    [InlineData(Writer.Rewrite)]
    [InlineData(Writer.Edit)]
    public async Task ClampedWriter_EndsAVisibleSpanBeforeTheWindow(Writer writer)
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var open = Guid.NewGuid();
        await DeleteUnkeyedSpansAsync();
        await SeedAsync(Legacy(open, "tt-open", now.AddDays(-3), null, null));
        var sent = Sent("tt-open", now.AddDays(-3), now.AddDays(-2));
        sent.Id = "tt-open";

        await WriteAsync(writer, clamped: true, sent);

        (await ReadAsync(open)).EndTimestamp.Should().Be(now.AddDays(-2));
        await using var scope = _provider.CreateAsyncScope();
        (await ClampedRepository(scope).GetStateSpanByIdAsync("tt-open")).Should().BeNull("the write lifts no later read");
    }

    public enum Release
    {
        Resend,
        Edit,
        Fold,
        Delete,
    }

    /// <summary>
    /// A clamped write takes away the span that ended a hidden one, which then runs into the window. The write goes
    /// through, and only a reader with the whole history is told who wrote the span it brought back.
    /// </summary>
    [Theory]
    [InlineData(Release.Resend)]
    [InlineData(Release.Edit)]
    [InlineData(Release.Fold)]
    [InlineData(Release.Delete)]
    public async Task ClampedWrite_ThatReopensAHiddenSpan_WithholdsItsSourceFromClampedReaders(Release release)
    {
        var (hidden, superseder) = await SeedHiddenSpanAsync();

        await ReleaseAsync(release, clamped: true);

        var row = await ReadAsync(hidden);
        row.Source.Should().Be("hidden-source");
        row.EndTimestamp.Should().Be(release == Release.Delete ? null : (await ReadAsync(superseder)).StartTimestamp);
        await using var scope = _provider.CreateAsyncScope();
        var clamped = ClampedRepository(scope);
        var read = await clamped.GetStateSpanByIdAsync("tt-hidden");
        read.Should().NotBeNull("the reopened span is in the window");
        read!.Source.Should().BeNull();
        read.Metadata.Should().ContainKey("reason").And.NotContainKey(StateSpanMetadataExtensions.OriginSourceKey);
        foreach (var spans in await ReadsAsync(clamped))
            spans.Single(s => s.OriginalId == "tt-hidden").Source.Should().BeNull();
        (await clamped.GetStateSpansAsync(source: "hidden-source")).Should().BeEmpty("a filter must not tell the source either");
        (await SourcesAsync(scope)).Should().NotContain("hidden-source");

        await using var owner = _provider.CreateAsyncScope();
        foreach (var spans in await ReadsAsync(Repository(owner)))
            spans.Single(s => s.OriginalId == "tt-hidden").Source.Should().Be("hidden-source");
        (await SourcesAsync(owner)).Should().Contain("hidden-source");
    }

    /// <summary>A write by an unclamped member reopens the same span, so no clamped credential brought it into the window.</summary>
    [Theory]
    [InlineData(Release.Resend)]
    [InlineData(Release.Delete)]
    public async Task UnclampedWrite_ThatReopensAHiddenSpan_ShowsItsSource(Release release)
    {
        var (hidden, _) = await SeedHiddenSpanAsync();

        await ReleaseAsync(release, clamped: false);

        (await ReadAsync(hidden)).ReopenedIntoWindow.Should().BeFalse();
        await using var scope = _provider.CreateAsyncScope();
        (await ClampedRepository(scope).GetStateSpanByIdAsync("tt-hidden"))!.Source.Should().Be("hidden-source");
    }

    [Fact]
    public async Task ClampedWrite_ThatReopensAVisibleSpan_ShowsItsSource()
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var superseder = Guid.NewGuid();
        var visible = Legacy(Guid.NewGuid(), "tt-hidden", now.AddDays(-5), now.AddHours(-20), superseder);
        visible.Source = "hidden-source";
        await DeleteUnkeyedSpansAsync();
        await SeedAsync(visible, Legacy(superseder, "tt-superseder", now.AddHours(-20), null, null));

        await ReleaseAsync(Release.Delete, clamped: true);

        await using var scope = _provider.CreateAsyncScope();
        var read = await ClampedRepository(scope).GetStateSpanByIdAsync("tt-hidden");
        (read!.EndTimestamp, read.Source).Should().Be((null, "hidden-source"));
    }

    /// <summary>
    /// The writer now reads the span and writes it. It is answered no source, and what is announced, which no clamped
    /// credential receives, names it. A fold hands back the source it read past the clamp.
    /// </summary>
    [Theory]
    [InlineData(Writer.Edit)]
    [InlineData(Writer.Fold)]
    [InlineData(Writer.Upsert)]
    public async Task ClampedWriteOfAReopenedSpan_IsAnsweredNoSource_AndStillWithholdsIt(Writer writer)
    {
        var (hidden, _) = await SeedHiddenSpanAsync();
        await ReleaseAsync(Release.Delete, clamped: true);
        var row = await ReadAsync(hidden);
        var sent = Sent("tt-hidden", row.StartTimestamp, DateTime.UtcNow.AddHours(-1));
        sent.Id = "tt-hidden";
        sent.Source = writer == Writer.Fold ? "hidden-source" : null;
        var announced = new List<StateSpan>();

        StateSpan? answered;
        await using (var scope = _provider.CreateAsyncScope())
        {
            var repository = ClampedRepository(scope, Publisher(announced));
            answered = writer switch
            {
                Writer.Edit => await repository.UpdateStateSpanAsync("tt-hidden", sent, WriteOrigin.Live),
                Writer.Fold => (await repository.UpdateStateSpansAsync([sent], WriteOrigin.Live)).Single(),
                _ => (await repository.BulkUpsertAsync([sent], WriteOrigin.Live)).Single().Span,
            };
        }

        answered!.Source.Should().BeNull();
        announced.Should().ContainSingle().Which.Source.Should().Be("hidden-source");
        var after = await ReadAsync(hidden);
        after.ReopenedIntoWindow.Should().BeTrue();
        if (writer == Writer.Edit)
            after.MetadataJson.Should().Contain("hidden-origin", "an edit hands back what the editor could read");
    }

    /// <summary>The mark is from a reopening whose span has since ended and left the window. An unclamped write brings it back.</summary>
    [Fact]
    public async Task AnUnclampedWrite_ThatReopensASpanMarkedLongAgo_ShowsItsSource()
    {
        var (hidden, _) = await SeedHiddenSpanAsync();
        await using (var seed = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant))
            await seed.StateSpans.Where(s => s.Id == hidden).ExecuteUpdateAsync(u => u.SetProperty(s => s.ReopenedIntoWindow, true));

        await ReleaseAsync(Release.Delete, clamped: false);

        (await ReadAsync(hidden)).ReopenedIntoWindow.Should().BeFalse();
    }

    /// <summary>
    /// A fold ends the visible suspension at its own start, which gives back the hidden one it had ended, and ends that
    /// one inside the window. The end it computed is stored in either order, and the source is withheld.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClampedFold_ThatTakesAwayTheSupersederOfAHiddenSpan_StoresTheEndItGivesThatSpan(bool hiddenFirst)
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var superseder = Suspension("suspend-later", "pump", now.AddDays(-3), null);
        var hidden = Suspension("suspend-hidden", "hidden-source", now.AddDays(-5), superseder.StartTimestamp);
        hidden.SupersededById = superseder.Id;
        await DeleteUnkeyedSpansAsync();
        await SeedAsync(superseder, hidden);
        var end = now.AddHours(-2);
        var (ended, emptied) = (Resent(hidden), Resent(superseder));
        (ended.Id, ended.EndTimestamp) = (hidden.LegacyId, end);
        (emptied.Id, emptied.EndTimestamp) = (superseder.LegacyId, superseder.StartTimestamp);

        await using var scope = _provider.CreateAsyncScope();
        var answered = await ClampedRepository(scope).UpdateStateSpansAsync(
            hiddenFirst ? [ended, emptied] : [emptied, ended], WriteOrigin.Live);

        answered.Count(s => s is null).Should().Be(1, "a span the writer could not read is not answered");
        var row = await ReadAsync(hidden.Id);
        (row.EndTimestamp, row.ReopenedIntoWindow).Should().Be((end, true));
    }

    [Fact]
    public async Task ClampedFold_ThatMovesAHiddenSpanIntoTheWindowByItself_IsRefused()
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var hidden = Suspension("suspend-hidden", "hidden-source", now.AddDays(-5), now.AddDays(-3));
        await DeleteUnkeyedSpansAsync();
        await SeedAsync(hidden);
        var moved = Resent(hidden);
        (moved.Id, moved.EndTimestamp) = (hidden.LegacyId, now.AddHours(-2));

        await using var scope = _provider.CreateAsyncScope();
        var write = () => ClampedRepository(scope).UpdateStateSpansAsync([moved], WriteOrigin.Live);

        await write.Should().ThrowAsync<HistoryClampRefusalException>();
        (await ReadAsync(hidden.Id)).EndTimestamp.Should().Be(now.AddDays(-3));
    }

    [Fact]
    public async Task AnUnclampedEnd_OfAReopenedSpan_ShowsItsSourceAgain()
    {
        var (hidden, _) = await SeedHiddenSpanAsync();
        await ReleaseAsync(Release.Delete, clamped: true);
        var row = await ReadAsync(hidden);
        var sent = Sent("tt-hidden", row.StartTimestamp, null);
        sent.Id = "tt-hidden";
        sent.Metadata = new Dictionary<string, object> { ["reason"] = "changed" };

        await WriteAsync(Writer.Edit, sent);
        (await ReadAsync(hidden)).ReopenedIntoWindow.Should().BeTrue("the edit gives no end");

        sent.EndTimestamp = DateTime.UtcNow.AddHours(-1);
        await WriteAsync(Writer.Edit, sent);
        (await ReadAsync(hidden)).ReopenedIntoWindow.Should().BeFalse();
    }

    /// <summary>A deleted span loses the end its superseder gave it, so the clamp shows it, and a member can restore it.</summary>
    [Fact]
    public async Task ClampedRestoreOfASpanItsDeleteReopened_IsAnsweredNoSource()
    {
        var (hidden, _) = await SeedHiddenSpanAsync(deleted: true);
        await ReleaseAsync(Release.Delete, clamped: true);
        var announced = new List<StateSpan>();

        await using var scope = _provider.CreateAsyncScope();
        var restored = await ClampedRepository(scope, Publisher(announced)).RestoreAsync(hidden, WriteOrigin.Live);

        restored.Source.Should().BeNull();
        announced.Should().ContainSingle().Which.Source.Should().Be("hidden-source");
    }

    private async Task<(Guid Hidden, Guid Superseder)> SeedHiddenSpanAsync(bool deleted = false)
    {
        var now = RecordTime.AtMillisecond(DateTime.UtcNow);
        var (hiddenId, superseder) = (Guid.NewGuid(), Guid.NewGuid());
        var hidden = Legacy(hiddenId, "tt-hidden", now.AddDays(-5), now.AddDays(-3), superseder);
        hidden.Source = "hidden-source";
        hidden.MetadataJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["reason"] = "sport",
            [StateSpanMetadataExtensions.OriginSourceKey] = "hidden-origin",
        });
        hidden.DeletedAt = deleted ? now.AddDays(-2) : null;
        await DeleteUnkeyedSpansAsync();
        await SeedAsync(hidden, Legacy(superseder, "tt-superseder", now.AddDays(-3), null, null));
        return (hiddenId, superseder);
    }

    private async Task ReleaseAsync(Release release, bool clamped)
    {
        var moved = Sent("tt-superseder", RecordTime.AtMillisecond(DateTime.UtcNow.AddHours(-2)), null);
        moved.Id = "tt-superseder";
        switch (release)
        {
            case Release.Resend:
                await WriteAsync(Writer.Upsert, clamped, moved);
                break;
            case Release.Edit:
                await WriteAsync(Writer.Edit, clamped, moved);
                break;
            case Release.Fold:
                await WriteAsync(Writer.Fold, clamped, moved);
                break;
            case Release.Delete:
                await using (var scope = _provider.CreateAsyncScope())
                {
                    var repository = clamped ? ClampedRepository(scope) : Repository(scope);
                    (await repository.DeleteStateSpanAsync("tt-superseder", WriteOrigin.Live)).Should().NotBeEmpty();
                }

                break;
        }
    }

    private static async Task<List<IEnumerable<StateSpan>>> ReadsAsync(StateSpanRepository repository)
    {
        var (from, to) = (DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        const StateSpanCategory category = StateSpanCategory.TemporaryTarget;
        return
        [
            await repository.GetStateSpansAsync(category),
            await repository.GetStateSpansInCategoriesAsync([category], null, null, null, null, null, 100, 0, true),
            await repository.GetByCategory(category, from, to),
            await repository.GetAllCopiesAsync(category, from, to),
        ];
    }

    private static async Task<List<string?>> SourcesAsync(AsyncServiceScope scope)
    {
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        var table = V4RecordTables.All.Single(t => t.Entity == typeof(StateSpanEntity));
        var since = DateTime.UtcNow.AddYears(-1);
        const string source = "hidden-source";
        var owned = await table.CountAsync(db, source, default);
        (await table.HoldsDataSourceAsync(db, source, default)).Should().Be(owned > 0);
        (await table.HoldsOwnedRowAsync(db, source, default)).Should().Be(owned > 0);
        (await table.Timed!.ExtentAsync(db, source, since, default)).Count.Should().Be(owned);
        (await table.LatestAsync(db, source, default)).HasValue.Should().Be(owned > 0);
        (await table.Timed!.EdgeAsync(db, source, latest: true, default)).HasValue.Should().Be(owned > 0);
        return
        [
            .. (await table.BucketsAsync(db, since, since, default)).Select(b => b.Key),
            .. (await table.WriterBucketsAsync(db, since, since, shownOnly: true, default)).Select(b => b.Device),
            owned > 0 ? source : null,
        ];
    }

    private static DateTime? At(double? hours) => hours is { } h ? Origin.AddHours(h) : null;

    private static StateSpan Sent(Written span) => new()
    {
        Id = span.Key,
        OriginalId = span.Key,
        Source = "connector",
        Category = span.Category,
        State = span.State,
        StartTimestamp = Origin.AddHours(span.Start),
        EndTimestamp = At(span.End),
    };

    private async Task SeedCaseAsync(SettleCase settle)
    {
        var ids = settle.Seeded.ToDictionary(s => s.Key, _ => Guid.CreateVersion7());
        var rows = settle.Seeded.ToDictionary(s => s.Key, s => new StateSpanEntity
        {
            Id = ids[s.Key],
            LegacyId = s.Key,
            Source = s.Key == settle.CopyOfA ? "other" : "connector",
            Category = s.Category,
            State = s.State,
            StartTimestamp = Origin.AddHours(s.Start),
            EndTimestamp = At(s.End),
            SupersededById = s.By is { } by ? ids[by] : null,
            DeletedAt = s.Deleted ? Origin : null,
        });
        await DeleteUnkeyedSpansAsync();
        await SeedAsync([.. rows.Values]);
        if (settle.CopyOfA is { } copy)
            await LinkAsync(rows["a"], rows[copy]);
    }

    /// <summary>
    /// Removes the spans <see cref="TenantReaderData.SeedTenantAsync"/> gives the tenant, which carry no legacy
    /// id and would succeed a case's spans.
    /// </summary>
    private async Task DeleteUnkeyedSpansAsync()
    {
        await using var seed = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        await seed.StateSpans.Where(s => s.LegacyId == null).ExecuteDeleteAsync();
    }

    private Task WriteAsync(Writer writer, params StateSpan[] spans) => WriteAsync(writer, clamped: false, spans);

    private async Task WriteAsync(Writer writer, bool clamped, params StateSpan[] spans)
    {
        await using var scope = _provider.CreateAsyncScope();
        var repository = clamped ? ClampedRepository(scope) : Repository(scope);
        switch (writer)
        {
            case Writer.Upsert:
                await repository.BulkUpsertAsync(spans, WriteOrigin.Live);
                break;
            case Writer.Fold:
                (await repository.UpdateStateSpansAsync(spans, WriteOrigin.Live)).Should().NotContainNulls();
                break;
            case Writer.Rewrite:
                (await repository.RewriteFromUpstreamAsync("connector", spans, WriteOrigin.Live)).Should().HaveCount(spans.Length);
                break;
            case Writer.Edit:
                foreach (var span in spans)
                    (await repository.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
                break;
        }
    }

    private async Task<Dictionary<string, (DateTime? End, string? By)>> OutcomeAsync()
    {
        await using var read = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        var rows = await read.StateSpans.IncludingDeleted().AsNoTracking().ToListAsync();
        var keys = rows.ToDictionary(s => s.Id, s => s.LegacyId!);
        return rows.ToDictionary(s => s.LegacyId!, s => (s.EndTimestamp, s.SupersededById is { } by ? keys[by] : null));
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
        Id = id,
        LegacyId = legacyId,
        Source = "connector",
        Category = "TemporaryTarget",
        State = "Custom",
        StartTimestamp = start,
        EndTimestamp = end,
        SupersededById = supersededBy,
    };

    private static StateSpan Sent(string originalId, DateTime start, DateTime? end) => new()
    {
        OriginalId = originalId,
        Source = "connector",
        Category = StateSpanCategory.TemporaryTarget,
        State = "Custom",
        StartTimestamp = start,
        EndTimestamp = end,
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

    private static IRecordChangePublisher Publisher(List<StateSpan> announced)
    {
        var publisher = new Mock<IRecordChangePublisher>();
        publisher
            .Setup(p => p.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback((RecordsChanged batch, CancellationToken _) => announced.AddRange(
                batch.Changes.SelectMany(c => c.Created.Concat(c.Updated)).OfType<StateSpan>()))
            .Returns(Task.CompletedTask);
        return publisher.Object;
    }

    private StateSpanRepository ClampedRepository(AsyncServiceScope scope, IRecordChangePublisher? changes = null)
    {
        scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        return Repository(scope, changes);
    }

    private StateSpanRepository Repository(AsyncServiceScope scope, IRecordChangePublisher? changes = null)
    {
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        return new StateSpanRepository(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<StateSpanRepository>.Instance,
            changes);
    }

    private async Task<StateSpanEntity> ReadAsync(Guid id)
    {
        await using var read = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        return await read.StateSpans.AsNoTracking().SingleAsync(s => s.Id == id);
    }
}
