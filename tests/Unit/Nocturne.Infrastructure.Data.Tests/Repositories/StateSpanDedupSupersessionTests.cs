using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Supersession and deduplication over exclusive-category state spans, through the repository's
/// upsert with the real deduplication pass behind it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public class StateSpanDedupSupersessionTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime T = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly DuplicateReconciler _dedup;
    private readonly StateSpanRepository _repository;

    public StateSpanDedupSupersessionTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _context = _db.CreateContext();
        _context.TenantId = TestTenantId;

        var dedupContext = _db.CreateContext();
        dedupContext.TenantId = TestTenantId;
        _dedup = DeduplicationModules.Reconciler(dedupContext.AsFactory());

        _repository = new StateSpanRepository(
            _context.AsFactory(), DeduplicationModules.Linker(dedupContext.AsFactory()), new TestAuditActor(),
            NullLogger<StateSpanRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static StateSpan PumpMode(string originalId, int seconds) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = PumpModeState.Automatic.ToString(),
        StartTimestamp = T.AddSeconds(seconds),
        Source = "loop://iPhone",
        OriginalId = originalId,
    };

    private static StateSpan Preset(StateSpanCategory category, string originalId, int seconds, string name) => new()
    {
        Category = category,
        State = category switch
        {
            StateSpanCategory.Override => OverrideState.Custom.ToString(),
            StateSpanCategory.TemporaryTarget => TemporaryTargetState.Active.ToString(),
            _ => ProfileState.Active.ToString(),
        },
        StartTimestamp = T.AddSeconds(seconds),
        Source = "Loop",
        OriginalId = originalId,
        Metadata = category == StateSpanCategory.Profile
            ? new Dictionary<string, object> { [StateSpanMetadataExtensions.ProfileNameKey] = name }
            : new Dictionary<string, object>
            {
                [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
                ["reason"] = name,
            },
    };

    private async Task UpsertInOrderAsync(IEnumerable<StateSpan> spans)
    {
        foreach (var span in spans)
            await _repository.UpsertStateSpanAsync(span, WriteOrigin.Live);
    }

    /// <summary>
    /// What every read shows of <paramref name="category"/>: the paged list, the chart's window read
    /// and the point-in-time read must agree, and each shows exactly one open span.
    /// </summary>
    private async Task<StateSpan> TheOneOpenSpanAsync(StateSpanCategory category, string? state)
    {
        var listed = (await _repository.GetStateSpansAsync(category: category)).ToList();
        var open = listed.Should().ContainSingle(s => s.IsActive).Subject;

        var charted = (await _repository.GetByCategories([category], T.AddHours(-1), T.AddHours(1)))[category];
        charted.Select(s => s.Id).Should().BeEquivalentTo(listed.Select(s => s.Id));

        var activeLater = await _repository.GetActiveAtAsync(category, state, T.AddMinutes(5));
        activeLater.Should().NotBeNull();
        activeLater!.Id.Should().Be(open.Id);
        return open;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASameStateSpanReReportedWithinTheWindow_LeavesOneOpenPrimary(bool laterFirst)
    {
        var first = PumpMode("pm-first", 0);
        var repeat = PumpMode("pm-repeat", 10);

        await UpsertInOrderAsync(laterFirst ? [repeat, first] : [first, repeat]);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle();
        await TheOneOpenSpanAsync(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString());
    }

    /// <summary>A copy edited into another category is a record of its own: neither delete takes the other.</summary>
    [Theory]
    [InlineData("target-a", "target-b", false)]
    [InlineData("target-b", "target-a", false)]
    [InlineData("target-a", "target-b", true)]
    [InlineData("target-b", "target-a", true)]
    public async Task ACopyMovedToAnotherCategory_OutlivesADeleteOfItsOldGroup(string moved, string deleted, bool bulk)
    {
        await UpsertInOrderAsync([
            Preset(StateSpanCategory.TemporaryTarget, "target-a", 0, "Exercise"),
            Preset(StateSpanCategory.TemporaryTarget, "target-b", 5, "Exercise")]);
        (await _repository.GetStateSpansAsync(category: StateSpanCategory.TemporaryTarget)).Should().ContainSingle();
        await _repository.UpdateStateSpanAsync(
            moved, Preset(StateSpanCategory.Override, moved, 0, "Exercise"), WriteOrigin.Live);

        if (bulk)
        {
            (await _context.AuditedSoftDeleteAsync(
                    _context.StateSpans.Where(s => s.LegacyId == deleted), auditContext: null, "reclassified", DuplicateDelete.EveryCopy))
                .Should().Be(1);
        }
        else
        {
            (await _repository.DeleteStateSpanAsync(deleted, WriteOrigin.Live)).Should().ContainSingle()
                .Which.Category.Should().Be(StateSpanCategory.TemporaryTarget);
        }

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override)).Should().ContainSingle()
            .Which.OriginalId.Should().Be(moved);
        (await _repository.GetStateSpansAsync(category: StateSpanCategory.TemporaryTarget)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 25, 50)]
    [InlineData(50, 25, 0)]
    [InlineData(25, 0, 50)]
    public async Task AThreeCopyChain_IsOneOpenPrimary(int a, int b, int c)
    {
        await UpsertInOrderAsync([PumpMode($"pm-{a}", a), PumpMode($"pm-{b}", b), PumpMode($"pm-{c}", c)]);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Should().ContainSingle();
        await TheOneOpenSpanAsync(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString());
    }

    /// <summary>
    /// The 50 s copy arrives before the 25 s one could join it to the 0 s copy, so it forms a group of
    /// its own and the chain shows as two spans until a reconcile merges them.
    /// </summary>
    [Fact]
    public async Task AThreeCopyChainArrivingEndsFirst_LeavesOneOpenPrimary()
    {
        await UpsertInOrderAsync([PumpMode("pm-0", 0), PumpMode("pm-50", 50), PumpMode("pm-25", 25)]);

        await TheOneOpenSpanAsync(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString());
    }

    [Fact]
    public async Task AThreeCopyChainInOneBatch_LeavesOneOpenPrimary()
    {
        await _repository.BulkUpsertAsync([PumpMode("pm-0", 0), PumpMode("pm-25", 25), PumpMode("pm-50", 50)], WriteOrigin.Live);

        await TheOneOpenSpanAsync(StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString());
    }

    [Theory]
    [InlineData(StateSpanCategory.Override, false)]
    [InlineData(StateSpanCategory.Override, true)]
    [InlineData(StateSpanCategory.TemporaryTarget, false)]
    [InlineData(StateSpanCategory.TemporaryTarget, true)]
    public async Task TwoPresetsWithinTheWindow_AreNotLinked_AndTheLaterSupersedesTheEarlier(
        StateSpanCategory category, bool laterFirst)
    {
        var earlier = Preset(category, "earlier", 0, "N Night");
        var later = Preset(category, "later", 10, "X Exercise");

        await UpsertInOrderAsync(laterFirst ? [later, earlier] : [earlier, later]);

        var spans = (await _repository.GetStateSpansAsync(category: category)).ToList();
        spans.Should().HaveCount(2);
        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows["earlier"].EndTimestamp.Should().Be(later.StartTimestamp);
        rows["earlier"].SupersededById.Should().Be(rows["later"].Id);
        (await TheOneOpenSpanAsync(category, null)).OriginalId.Should().Be("later");

        var ids = rows.Values.Select(s => s.Id).ToList();
        var canonicals = await _context.LinkedRecords.AsNoTracking()
            .Where(lr => ids.Contains(lr.RecordId))
            .Select(lr => lr.CanonicalId)
            .ToListAsync();
        canonicals.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(StateSpanCategory.Override)]
    [InlineData(StateSpanCategory.TemporaryTarget)]
    public async Task TheSamePresetReReportedWithinTheWindow_LeavesOneOpenPrimary(StateSpanCategory category)
    {
        await UpsertInOrderAsync([Preset(category, "first", 0, "N Night"), Preset(category, "repeat", 10, "N Night")]);

        (await _repository.GetStateSpansAsync(category: category)).Should().ContainSingle();
        await TheOneOpenSpanAsync(category, null);
    }

    private static StateSpan LoopOverrideTreatment(DateTime? end) => new()
    {
        Category = StateSpanCategory.Override,
        State = OverrideState.Custom.ToString(),
        StartTimestamp = T,
        EndTimestamp = end,
        Source = "loop://iPhone",
        OriginalId = "treatment-1",
        Metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
            ["reason"] = "N Night",
        },
    };

    private static StateSpan LoopOverrideDeviceStatus(DateTime? end) => new()
    {
        Category = StateSpanCategory.Override,
        State = OverrideState.Custom.ToString(),
        StartTimestamp = T.AddSeconds(5),
        EndTimestamp = end,
        Source = "iPhone",
        OriginalId = "devicestatus-1",
        Metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.DeviceStatusCollection,
            ["name"] = "Night",
        },
    };

    /// <summary>
    /// Loop reports one override as a treatment and as a device status, which deduplication links into one
    /// group. Which copy is the primary depends on the order and the ends, so a read that leaves out the hidden
    /// copies can lose the device status one; the all-copies read never does.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task LoopsTwoRecordsOfOneOverride_AreOneVisibleSpan_AndTheAllCopiesReadHasBoth(
        bool deviceStatusFirst, bool treatmentEnds, bool deviceStatusEnds)
    {
        var treatment = LoopOverrideTreatment(treatmentEnds ? T.AddHours(1) : null);
        var deviceStatus = LoopOverrideDeviceStatus(deviceStatusEnds ? T.AddHours(1) : null);

        await UpsertInOrderAsync(deviceStatusFirst ? [deviceStatus, treatment] : [treatment, deviceStatus]);

        (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override)).Should().ContainSingle();
        var copies = await _repository.GetAllCopiesAsync(StateSpanCategory.Override, T.AddMinutes(-2), T.AddMinutes(3));
        copies.Select(c => c.OriginalId).Should().Equal("treatment-1", "devicestatus-1");
        copies.Single(c => c.Metadata.IsFromDeviceStatus()).OriginalId.Should().Be("devicestatus-1");
    }

    private static StateSpan Suspension(string originalId, string source) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = PumpModeState.Suspended.ToString(),
        StartTimestamp = T,
        Source = source,
        OriginalId = originalId,
    };

    /// <summary>
    /// Two uploaders report one suspension at one instant, so neither ends the other and deduplication
    /// links them. A resume in a later batch reaches only the shown copy, as a fold reads it.
    /// </summary>
    [Fact]
    public async Task AResumeOfTheShownCopyOfALinkedSuspension_EndsEveryCopy_AndTheRepairKeepsItEnded()
    {
        await UpsertInOrderAsync([Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b")]);
        (await _context.LinkedRecords.AsNoTracking().Select(l => l.CanonicalId).Distinct().ToListAsync())
            .Should().ContainSingle();
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle().Subject;
        var resumedAt = T.AddMinutes(20);

        shown.EndTimestamp = resumedAt;
        await _repository.UpdateStateSpansAsync([shown], WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().Select(s => s.EndTimestamp).ToListAsync())
            .Should().Equal(resumedAt, resumedAt);
        await TheSuspensionReadsEndedAtAsync(resumedAt);

        await _dedup.RepairStateSpanPrimariesAsync();

        await TheSuspensionReadsEndedAtAsync(resumedAt);
    }

    /// <summary>
    /// A resume at the instant of a linked suspension ends both copies at their own start, so neither ends
    /// anything, and the suspension they cut short runs on.
    /// </summary>
    [Fact]
    public async Task AResumeAtTheStartOfALinkedSuspension_ReleasesTheSuspensionEitherCopyEnded()
    {
        var before = Suspension("suspend-before", "uploader-a");
        before.StartTimestamp = T.AddMinutes(-10);
        await UpsertInOrderAsync([before, Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b")]);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.OriginalId != "suspend-before");

        shown.EndTimestamp = T;
        await _repository.UpdateStateSpansAsync([shown], WriteOrigin.Live);

        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows["suspend-a"].EndTimestamp.Should().Be(T);
        rows["suspend-b"].EndTimestamp.Should().Be(T);
        rows["suspend-before"].EndTimestamp.Should().BeNull();
        rows["suspend-before"].SupersededById.Should().BeNull();
    }

    [Fact]
    public async Task TwoCopiesEndedTogether_GiveAnOpenCopyTheEarlierEnd()
    {
        await UpsertInOrderAsync([
            Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b"),
            Suspension("suspend-c", "uploader-c")]);
        var copies = (await _repository.GetAllCopiesAsync(StateSpanCategory.PumpMode, T.AddMinutes(-1), T.AddMinutes(1)))
            .Where(c => c.OriginalId != "suspend-c")
            .ToList();
        foreach (var copy in copies)
            copy.EndTimestamp = copy.OriginalId == "suspend-a" ? T.AddMinutes(25) : T.AddMinutes(20);

        await _repository.UpdateStateSpansAsync(copies, WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "suspend-c"))
            .EndTimestamp.Should().Be(T.AddMinutes(20));
    }

    [Fact]
    public async Task AnEndedSuspensionEndedAgainAtItsOwnStart_ReleasesTheSuspensionItEnded()
    {
        var before = Suspension("suspend-before", "uploader-a");
        before.StartTimestamp = T.AddMinutes(-10);
        var ended = Suspension("suspend-a", "uploader-a");
        ended.EndTimestamp = T.AddMinutes(20);
        await UpsertInOrderAsync([before, ended]);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.OriginalId == "suspend-a");

        shown.EndTimestamp = T;
        await _repository.UpdateStateSpansAsync([shown], WriteOrigin.Live);

        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows["suspend-a"].EndTimestamp.Should().Be(T);
        rows["suspend-before"].EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// The treatment copy of a Loop override carries the end Loop planned, and its device status copy, which
    /// starts with it, is still open. Writing the closed copy again ends nothing, and an end of the open copy
    /// leaves the planned one alone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClosedCopyOfALoopOverride_NeitherEndsTheOpenCopyWhenWrittenAgainNorTakesItsEnd(bool endTheOpenCopy)
    {
        var planned = T.AddHours(1);
        var deviceStatus = LoopOverrideDeviceStatus(null);
        deviceStatus.StartTimestamp = T;
        await UpsertInOrderAsync([LoopOverrideTreatment(planned), deviceStatus]);
        var copies = await _repository.GetAllCopiesAsync(StateSpanCategory.Override, T.AddMinutes(-2), T.AddMinutes(3));
        var end = T.AddMinutes(30);

        if (endTheOpenCopy)
        {
            var open = copies.Single(c => c.OriginalId == "devicestatus-1");
            open.EndTimestamp = end;
            await _repository.UpdateStateSpansAsync([open], WriteOrigin.Live);
        }
        else
        {
            await _repository.UpsertStateSpanAsync(LoopOverrideTreatment(planned), WriteOrigin.Live);
        }

        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows["treatment-1"].EndTimestamp.Should().Be(planned);
        rows["devicestatus-1"].EndTimestamp.Should().Be(endTheOpenCopy ? end : null);
    }

    [Fact]
    public async Task DeletingACopy_DeletesTheOtherCopiesOfItsGroupAndNoOtherGroup()
    {
        await UpsertInOrderAsync([
            Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b"),
            LoopOverrideTreatment(null), LoopOverrideDeviceStatus(null)]);

        var deleted = await _repository.DeleteStateSpanAsync("suspend-a", WriteOrigin.Live);

        deleted.Select(s => s.OriginalId).Should().BeEquivalentTo(["suspend-a", "suspend-b"]);
        (await _context.StateSpans.AsNoTracking().Where(s => s.DeletedAt == null).Select(s => s.LegacyId).ToListAsync())
            .Should().BeEquivalentTo(["treatment-1", "devicestatus-1"]);
    }

    [Fact]
    public async Task DeletingATemporaryTarget_ReopensTheOneItsEarlierCopyEnded()
    {
        var running = Preset(StateSpanCategory.TemporaryTarget, "running", -3600, "Eating soon");
        var relayed = Preset(StateSpanCategory.TemporaryTarget, "relayed", 0, "Exercise");
        relayed.Source = DataSources.TidepoolConnector;
        var own = Preset(StateSpanCategory.TemporaryTarget, "own", 10, "Exercise");
        own.Source = DataSources.AndroidAps;
        await UpsertInOrderAsync([running, relayed, own]);
        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows["running"].SupersededById.Should().Be(rows["relayed"].Id);

        await _repository.DeleteStateSpanAsync("own", WriteOrigin.Live);

        var left = await _context.StateSpans.AsNoTracking().Where(s => s.DeletedAt == null).ToListAsync();
        var open = left.Should().ContainSingle().Subject;
        (open.LegacyId, open.EndTimestamp, open.SupersededById).Should().Be(("running", (DateTime?)null, (Guid?)null));
    }

    [Fact]
    public async Task AnEditEndingTheShownCopyOfALinkedSuspension_EndsEveryCopy_AndTheRepairKeepsItEnded()
    {
        await UpsertInOrderAsync([Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b")]);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle().Subject;
        var resumedAt = T.AddMinutes(20);

        shown.EndTimestamp = resumedAt;
        await _repository.UpdateStateSpanAsync(shown.Id!, shown, WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().Select(s => s.EndTimestamp).ToListAsync())
            .Should().Equal(resumedAt, resumedAt);
        await _dedup.RepairStateSpanPrimariesAsync();
        await TheSuspensionReadsEndedAtAsync(resumedAt);
    }

    /// <summary>A client that keeps finer times than the store sends back the end supersession gave the span.</summary>
    [Fact]
    public async Task AnEditSendingASupersededEndAtAFinerTime_KeepsItsSupersession()
    {
        await UpsertInOrderAsync([PumpMode("pm-0", 0), PumpMode("pm-50", 50)]);
        var superseder = await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "pm-50");
        var edited = (await _repository.GetAllCopiesAsync(StateSpanCategory.PumpMode, T.AddMinutes(-1), T.AddMinutes(1)))
            .Single(c => c.OriginalId == "pm-0");
        edited.EndTimestamp = T.AddSeconds(50).AddTicks(5_000);

        await _repository.UpdateStateSpanAsync(edited.Id!, edited, WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "pm-0"))
            .Should().BeEquivalentTo(new { EndTimestamp = (DateTime?)T.AddSeconds(50), SupersededById = (Guid?)superseder.Id });
    }

    [Theory]
    [InlineData(nameof(StateSpanCategory.Override), nameof(PumpModeState.Suspended))]
    [InlineData(nameof(StateSpanCategory.PumpMode), nameof(PumpModeState.Automatic))]
    public async Task EndingACopy_LeavesALinkedCopyNowOfAnotherCategoryOrStateOpen(string category, string state)
    {
        await UpsertInOrderAsync([Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b")]);
        await StoreAsync(["suspend-b"], u => u.SetProperty(s => s.Category, category).SetProperty(s => s.State, state));
        var ended = (await _repository.GetAllCopiesAsync(StateSpanCategory.PumpMode, T.AddMinutes(-1), T.AddMinutes(1)))
            .Single(c => c.OriginalId == "suspend-a");

        ended.EndTimestamp = T.AddMinutes(20);
        await _repository.UpdateStateSpansAsync([ended], WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "suspend-b"))
            .EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// Two uploaders report one override at one instant, which deduplication links. One then sends its copy
    /// again with another preset, which is another override.
    /// </summary>
    [Fact]
    public async Task EndingACopy_LeavesALinkedCopyNowOfAnotherPresetOpen()
    {
        await UpsertInOrderAsync([Override("override-a", "uploader-a", "N Night"), Override("override-b", "uploader-b", "N Night")]);
        (await _context.LinkedRecords.AsNoTracking().Select(l => l.CanonicalId).Distinct().ToListAsync())
            .Should().ContainSingle();
        await _repository.UpsertStateSpanAsync(Override("override-b", "uploader-b", "S Sport"), WriteOrigin.Live);
        var ended = (await _repository.GetAllCopiesAsync(StateSpanCategory.Override, T.AddMinutes(-1), T.AddMinutes(1)))
            .Single(c => c.OriginalId == "override-a");

        ended.EndTimestamp = T.AddMinutes(20);
        await _repository.UpdateStateSpansAsync([ended], WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "override-b"))
            .EndTimestamp.Should().BeNull();

        static StateSpan Override(string originalId, string source, string name)
        {
            var span = Preset(StateSpanCategory.Override, originalId, 0, name);
            span.Source = source;
            return span;
        }
    }

    /// <summary>
    /// A resume ended both copies of a linked suspension. The hidden copy's uploader then sends its suspend
    /// again, open, as a fold does when it reads no stored span under that key, since reads leave the copy out.
    /// </summary>
    [Fact]
    public async Task AHiddenCopySentAgainOpen_KeepsItsEnd_WhileTheShownCopyIsEnded()
    {
        var sources = new Dictionary<string, string> { ["suspend-a"] = "uploader-a", ["suspend-b"] = "uploader-b" };
        await UpsertInOrderAsync([.. sources.Select(s => Suspension(s.Key, s.Value))]);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle().Subject;
        var resumedAt = T.AddMinutes(20);
        shown.EndTimestamp = resumedAt;
        await _repository.UpdateStateSpansAsync([shown], WriteOrigin.Live);
        var hidden = sources.Single(s => s.Key != shown.OriginalId);

        await _repository.UpsertStateSpanAsync(Suspension(hidden.Key, hidden.Value), WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().Select(s => s.EndTimestamp).ToListAsync())
            .Should().Equal(resumedAt, resumedAt);
        await _dedup.RepairStateSpanPrimariesAsync();
        await TheSuspensionReadsEndedAtAsync(resumedAt);
    }

    [Fact]
    public async Task AnEditOpeningAHiddenCopyAgain_KeepsItsEnd_WhileTheShownCopyIsEnded()
    {
        await UpsertInOrderAsync([Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b")]);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle().Subject;
        var resumedAt = T.AddMinutes(20);
        shown.EndTimestamp = resumedAt;
        await _repository.UpdateStateSpansAsync([shown], WriteOrigin.Live);
        var hidden = (await _repository.GetAllCopiesAsync(StateSpanCategory.PumpMode, T.AddMinutes(-1), T.AddMinutes(1)))
            .Single(c => c.Id != shown.Id);

        hidden.EndTimestamp = null;
        var edited = await _repository.UpdateStateSpanAsync(hidden.Id!, hidden, WriteOrigin.Live);

        edited!.EndTimestamp.Should().Be(resumedAt);
        (await _context.StateSpans.AsNoTracking().Select(s => s.EndTimestamp).ToListAsync())
            .Should().Equal(resumedAt, resumedAt);
    }

    /// <summary>
    /// Another mode ended the hidden copy between the two reports of one mode. The edit moves the copy past that
    /// end, so the shown copy does not hold it there.
    /// </summary>
    [Fact]
    public async Task AnEditMovingAHiddenCopyPastItsStoredEnd_DoesNotGetThatEndBack()
    {
        var between = PumpMode("pm-between", 5);
        between.State = PumpModeState.Manual.ToString();
        await UpsertInOrderAsync([PumpMode("pm-hidden", 0), PumpMode("pm-shown", 10), between]);
        var copies = (await _repository.GetAllCopiesAsync(StateSpanCategory.PumpMode, T.AddMinutes(-1), T.AddMinutes(1)))
            .ToDictionary(c => c.OriginalId!);
        copies["pm-shown"].EndTimestamp = T.AddMinutes(20);
        await _repository.UpdateStateSpansAsync([copies["pm-shown"]], WriteOrigin.Live);
        var before = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        before["pm-shown"].IsDuplicate.Should().BeFalse();
        before["pm-hidden"].IsDuplicate.Should().BeTrue();
        before["pm-hidden"].EndTimestamp.Should().Be(T.AddSeconds(5));

        var moved = copies["pm-hidden"];
        moved.StartTimestamp = T.AddSeconds(7);
        moved.EndTimestamp = T.AddSeconds(5);
        await _repository.UpdateStateSpanAsync(moved.Id!, moved, WriteOrigin.Live);

        var row = await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "pm-hidden");
        row.StartTimestamp.Should().Be(T.AddSeconds(7));
        row.EndTimestamp.Should().Be(T.AddSeconds(10), "it opens, and ends at the next span on its line");
    }

    /// <summary>
    /// Two hidden copies of a running suspension were ended by their own uploaders. One sent again open runs
    /// again: the shown copy is open, and the other hidden copy's end does not hold it.
    /// </summary>
    [Fact]
    public async Task AHiddenCopySentAgainOpen_OpensAgain_WhileTheShownCopyIsOpen()
    {
        var sources = new Dictionary<string, string>
        {
            ["suspend-a"] = "uploader-a",
            ["suspend-b"] = "uploader-b",
            ["suspend-c"] = "uploader-c",
        };
        await UpsertInOrderAsync([.. sources.Select(s => Suspension(s.Key, s.Value))]);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle().Subject;
        string[] hidden = [.. sources.Keys.Where(k => k != shown.OriginalId)];
        await StoreAsync(hidden, u => u.SetProperty(s => s.EndTimestamp, T.AddMinutes(20)));

        await _repository.UpsertStateSpanAsync(Suspension(hidden[0], sources[hidden[0]]), WriteOrigin.Live);

        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows[hidden[0]].EndTimestamp.Should().BeNull();
        rows[hidden[1]].EndTimestamp.Should().Be(T.AddMinutes(20));
        rows[shown.OriginalId!].EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// The device status copy of a Loop override starts after the treatment copy, so the treatment copy's end
    /// does not reach it, and sent again open it runs again.
    /// </summary>
    [Fact]
    public async Task ALaterHiddenCopySentAgainOpen_OpensAgain_ThoughTheShownCopyBeforeItEnded()
    {
        await UpsertInOrderAsync([LoopOverrideTreatment(null), LoopOverrideDeviceStatus(null)]);
        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "devicestatus-1"))
            .IsDuplicate.Should().BeTrue();
        var treatment = (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override))
            .Should().ContainSingle().Subject;
        treatment.EndTimestamp = T.AddMinutes(30);
        await _repository.UpdateStateSpansAsync([treatment], WriteOrigin.Live);
        await StoreAsync(["devicestatus-1"], u => u.SetProperty(s => s.EndTimestamp, T.AddMinutes(40)));

        await _repository.UpsertStateSpanAsync(LoopOverrideDeviceStatus(null), WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "devicestatus-1"))
            .EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// The hidden copy of a linked suspension names its uploader's automatic mode, which is on another line and
    /// so never ends a suspension (<see cref="StateSpanSuccession.Follows"/>), and a resume ended the shown copy
    /// where that span starts. The copy sent again open keeps its end and drops the pointer, whether or not the
    /// span it names moves in the same batch.
    /// </summary>
    [Fact]
    public async Task AHiddenCopySentAgainOpen_NamingASpanThatDoesNotFollowIt_KeepsItsEndAndNoPointer()
    {
        var sources = new Dictionary<string, string> { ["suspend-a"] = "uploader-a", ["suspend-b"] = "uploader-b" };
        await UpsertInOrderAsync([.. sources.Select(s => Suspension(s.Key, s.Value))]);
        var hidden = (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.IsDuplicate)).LegacyId!;
        await _repository.UpsertStateSpanAsync(Automatic(20), WriteOrigin.Live);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.OriginalId != "automatic");
        shown.EndTimestamp = T.AddMinutes(20);
        await _repository.UpdateStateSpansAsync([shown], WriteOrigin.Live);
        var automatic = await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "automatic");
        await StoreAsync([hidden], u => u.SetProperty(s => s.SupersededById, automatic.Id));

        await _repository.BulkUpsertAsync([Automatic(30), Suspension(hidden, sources[hidden])], WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == hidden))
            .Should().BeEquivalentTo(new { EndTimestamp = (DateTime?)T.AddMinutes(20), SupersededById = (Guid?)null });

        StateSpan Automatic(int minutes)
        {
            var span = PumpMode("automatic", minutes * 60);
            span.Source = sources[hidden];
            return span;
        }
    }

    /// <summary>
    /// A later suspension ended both copies of a linked suspension, and the shown copy's resume, sent after it,
    /// ended that copy earlier. The later suspension is then sent again with a start before the linked one, so
    /// it no longer ends the hidden copy, and nothing after the hidden copy would end it if it were reopened.
    /// </summary>
    [Fact]
    public async Task ALaterSuspensionMovedBeforeALinkedSuspension_LeavesTheHiddenCopyEnded_AndThePumpResumed()
    {
        await ALinkedSuspensionEndedByALaterOneAndResumedBeforeItAsync();
        var later = LaterSuspension();
        later.StartTimestamp = T.AddMinutes(-10);

        await _repository.UpsertStateSpanAsync(later, WriteOrigin.Live);

        await TheCopiesEndAtAndThePumpReadsResumedAsync(T.AddMinutes(15));
    }

    /// <summary>
    /// As <see cref="ALaterSuspensionMovedBeforeALinkedSuspension_LeavesTheHiddenCopyEnded_AndThePumpResumed"/>,
    /// with the later suspension deleted while it runs, so it gives the hidden copy no end of its own.
    /// </summary>
    [Fact]
    public async Task ARunningLaterSuspensionDeleted_LeavesTheHiddenCopyOfALinkedSuspensionEnded_AndThePumpResumed()
    {
        await ALinkedSuspensionEndedByALaterOneAndResumedBeforeItAsync();
        var later = await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "suspend-later");

        (await _repository.DeleteStateSpanAsync(later.Id.ToString(), WriteOrigin.Live)).Should().ContainSingle();

        await TheCopiesEndAtAndThePumpReadsResumedAsync(T.AddMinutes(15));
    }

    /// <summary>
    /// The batch that moves the later suspension before the linked one also carries the shown copy's resume.
    /// The release reopens both copies, and the shown copy is read as the batch ends it, whether the resume
    /// changes its end, or only its pointer, at the later suspension's old start, or ends it after that start.
    /// The hidden copy keeps its end.
    /// </summary>
    [Theory]
    [InlineData(15)]
    [InlineData(20)]
    [InlineData(25)]
    public async Task ALaterSuspensionMovedInTheBatchThatResumesTheShownCopy_LeavesTheHiddenCopyEnded(int resumedAfter)
    {
        await UpsertInOrderAsync([Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b"), LaterSuspension()]);
        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.OriginalId != "suspend-later");
        var resumed = Suspension(shown.OriginalId!, shown.Source!);
        resumed.EndTimestamp = T.AddMinutes(resumedAfter);
        var later = LaterSuspension();
        later.StartTimestamp = T.AddMinutes(-10);

        await _repository.BulkUpsertAsync([later, resumed], WriteOrigin.Live);

        await TheCopiesEndAtAndThePumpReadsResumedAsync(T.AddMinutes(resumedAfter));
    }

    /// <summary>
    /// The hidden copy, ended by the later suspension, is sent again open, as its uploader first sent it, which
    /// leaves it unchanged, in the batch that makes the later suspension end nothing. The upload answers the
    /// copy as the release leaves it stored.
    /// </summary>
    [Fact]
    public async Task AHiddenCopySentAgainUnchanged_InTheBatchThatReleasesIt_IsAnsweredEnded()
    {
        var hidden = await ALinkedSuspensionEndedByALaterOneAndResumedBeforeItAsync();
        var later = LaterSuspension();
        later.EndTimestamp = later.StartTimestamp;

        var answered = await _repository.BulkUpsertAsync([Suspension(hidden, $"uploader-{hidden[^1]}"), later], WriteOrigin.Live);

        answered[0].Span.EndTimestamp.Should().Be(T.AddMinutes(20));
        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == hidden))
            .EndTimestamp.Should().Be(T.AddMinutes(20));
    }

    /// <summary>
    /// The hidden copy, ended by the later suspension, is sent again open by its uploader in the batch that moves
    /// the later suspension after its old start or before the linked one, or makes it end nothing. Nothing else
    /// ends the linked suspension, so its shown copy runs, or ends where the later suspension now starts, and the
    /// pump reads suspended. The hidden copy's end is not asserted.
    /// </summary>
    [Theory]
    [InlineData(30, false, 25)]
    [InlineData(-10, false, 30)]
    [InlineData(20, true, 30)]
    public async Task AHiddenCopySentAgainOpen_InTheBatchThatMovesTheLaterSuspension_LeavesTheShownCopyRunningOrEndedAtIt_AndThePumpSuspended(
        int laterStartsAfter, bool laterEndsNothing, int suspendedAfter)
    {
        await UpsertInOrderAsync([Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b"), LaterSuspension()]);
        var hidden = (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.IsDuplicate)).LegacyId!;
        var later = LaterSuspension();
        later.StartTimestamp = T.AddMinutes(laterStartsAfter);
        if (laterEndsNothing)
            later.EndTimestamp = later.StartTimestamp;

        await _repository.BulkUpsertAsync([later, Suspension(hidden, $"uploader-{hidden[^1]}")], WriteOrigin.Live);

        var laterId = (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "suspend-later")).Id;
        var copyEnd = laterStartsAfter > 0 && !laterEndsNothing
            ? new { EndTimestamp = (DateTime?)later.StartTimestamp, SupersededById = (Guid?)laterId }
            : new { EndTimestamp = (DateTime?)null, SupersededById = (Guid?)null };
        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId != "suspend-later" && !s.IsDuplicate))
            .Should().BeEquivalentTo(copyEnd);

        await _dedup.RepairStateSpanPrimariesAsync();

        (await _repository.GetActiveAtAsync(
                StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), T.AddMinutes(suspendedAfter)))
            .Should().NotBeNull();
    }

    /// <summary>
    /// A later override ended both copies of a Loop override, and the treatment copy's end, sent after it, ended
    /// that copy earlier. The device status copy started after the treatment copy, so that end does not hold
    /// it, and deleting the later override leaves it running.
    /// </summary>
    [Fact]
    public async Task ARunningLaterOverrideDeleted_LeavesTheLaterCopyOfALoopOverrideRunning_ThoughTheEarlierCopyEnded()
    {
        await UpsertInOrderAsync([
            LoopOverrideTreatment(null), LoopOverrideDeviceStatus(null),
            Preset(StateSpanCategory.Override, "override-later", 30 * 60, "W Workout")]);
        var later = await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "override-later");
        var endedByLater = new { EndTimestamp = (DateTime?)T.AddMinutes(30), SupersededById = (Guid?)later.Id };
        await _repository.UpsertStateSpanAsync(LoopOverrideTreatment(T.AddMinutes(20)), WriteOrigin.Live);
        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows["treatment-1"].Should().BeEquivalentTo(new { EndTimestamp = (DateTime?)T.AddMinutes(20), IsDuplicate = false });
        rows["devicestatus-1"].Should().BeEquivalentTo(endedByLater);
        rows["devicestatus-1"].IsDuplicate.Should().BeTrue();

        (await _repository.DeleteStateSpanAsync(later.Id.ToString(), WriteOrigin.Live)).Should().ContainSingle();

        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "devicestatus-1"))
            .EndTimestamp.Should().BeNull();
    }

    private static StateSpan LaterSuspension()
    {
        var later = Suspension("suspend-later", "uploader-c");
        later.StartTimestamp = T.AddMinutes(20);
        return later;
    }

    /// <returns>The original id of the hidden copy.</returns>
    private async Task<string> ALinkedSuspensionEndedByALaterOneAndResumedBeforeItAsync()
    {
        await UpsertInOrderAsync([Suspension("suspend-a", "uploader-a"), Suspension("suspend-b", "uploader-b"), LaterSuspension()]);
        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        var endedByLater = new { EndTimestamp = (DateTime?)T.AddMinutes(20), SupersededById = (Guid?)rows["suspend-later"].Id };
        rows["suspend-a"].Should().BeEquivalentTo(endedByLater);
        rows["suspend-b"].Should().BeEquivalentTo(endedByLater);
        var shown = rows.Values.Single(s => s.LegacyId != "suspend-later" && !s.IsDuplicate).LegacyId!;
        var resume = Suspension(shown, $"uploader-{shown[^1]}");
        resume.EndTimestamp = T.AddMinutes(15);

        await _repository.UpsertStateSpanAsync(resume, WriteOrigin.Live);

        var hidden = shown == "suspend-a" ? "suspend-b" : "suspend-a";
        rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows[shown].Should().BeEquivalentTo(
            new { EndTimestamp = (DateTime?)T.AddMinutes(15), SupersededById = (Guid?)null, IsDuplicate = false });
        rows[hidden].Should().BeEquivalentTo(endedByLater);
        return hidden;
    }

    private async Task TheCopiesEndAtAndThePumpReadsResumedAsync(DateTime shownEnd)
    {
        var copies = await _context.StateSpans.AsNoTracking()
            .Where(s => s.LegacyId != "suspend-later")
            .ToDictionaryAsync(s => s.IsDuplicate);
        copies[false].Should().BeEquivalentTo(new { EndTimestamp = (DateTime?)shownEnd, SupersededById = (Guid?)null });
        copies[true].Should().BeEquivalentTo(new { EndTimestamp = (DateTime?)T.AddMinutes(20), SupersededById = (Guid?)null });

        await _dedup.RepairStateSpanPrimariesAsync();

        (await _repository.GetActiveAtAsync(
                StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), T.AddMinutes(30)))
            .Should().BeNull();
    }

    private async Task StoreAsync(
        IReadOnlyCollection<string> originalIds,
        Action<UpdateSettersBuilder<StateSpanEntity>> set)
    {
        await _context.StateSpans.Where(s => originalIds.Contains(s.LegacyId!)).ExecuteUpdateAsync(set);
        _context.ChangeTracker.Clear();
    }

    private async Task TheSuspensionReadsEndedAtAsync(DateTime end)
    {
        (await _repository.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle().Which.EndTimestamp.Should().Be(end);
        (await _repository.GetActiveAtAsync(
                StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), end.AddMinutes(5)))
            .Should().BeNull();
    }

    /// <summary>
    /// The treatment copy of a Loop override starts before its device status copy, and neither ends the
    /// other. Ending the later copy ends the earlier; ending the earlier leaves the later running, and the
    /// group shows it, since the override is still in effect.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndingOneCopyOfALoopOverride_EndsTheOpenCopiesThatStartedNoLater(bool endTheDeviceStatusCopy)
    {
        await UpsertInOrderAsync([LoopOverrideTreatment(null), LoopOverrideDeviceStatus(null)]);
        var ended = endTheDeviceStatusCopy ? "devicestatus-1" : "treatment-1";
        var other = endTheDeviceStatusCopy ? "treatment-1" : "devicestatus-1";
        var copy = (await _repository.GetAllCopiesAsync(StateSpanCategory.Override, T.AddMinutes(-2), T.AddMinutes(3)))
            .Single(c => c.OriginalId == ended);
        var end = T.AddMinutes(30);

        copy.EndTimestamp = end;
        await _repository.UpdateStateSpansAsync([copy], WriteOrigin.Live);

        var rows = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows[ended].EndTimestamp.Should().Be(end);
        rows[other].EndTimestamp.Should().Be(endTheDeviceStatusCopy ? end : null);

        await _dedup.RepairStateSpanPrimariesAsync();

        var shown = (await _repository.GetStateSpansAsync(category: StateSpanCategory.Override))
            .Should().ContainSingle().Subject;
        shown.EndTimestamp.Should().Be(endTheDeviceStatusCopy ? end : null);
        if (!endTheDeviceStatusCopy)
            shown.OriginalId.Should().Be("devicestatus-1");
    }

    [Fact]
    public async Task TheAllCopiesRead_LeavesOutDeletedSpans_OtherCategoriesAndSpansOutsideTheRange()
    {
        var kept = LoopOverrideTreatment(null);
        var deleted = LoopOverrideDeviceStatus(null);
        deleted.OriginalId = "deleted-1";
        deleted.Metadata!["name"] = "Other";
        var earlier = Preset(StateSpanCategory.Override, "ended-before", -3600, "X Exercise");
        earlier.EndTimestamp = T.AddMinutes(-30);
        var later = Preset(StateSpanCategory.Override, "starts-after", 3600, "R Run");
        var otherCategory = PumpMode("pump", 0);
        await UpsertInOrderAsync([kept, deleted, earlier, later, otherCategory]);
        var deletedRow = await _context.StateSpans.SingleAsync(s => s.LegacyId == "deleted-1");
        deletedRow.DeletedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var copies = await _repository.GetAllCopiesAsync(StateSpanCategory.Override, T.AddMinutes(-2), T.AddMinutes(3));

        copies.Select(c => c.OriginalId).Should().Equal("treatment-1");
    }

    [Fact]
    public async Task TheAllCopiesRead_WithNoLaterBound_KeepsEverySpanNotEndedBeforeItsStart()
    {
        var kept = LoopOverrideTreatment(null);
        var earlier = Preset(StateSpanCategory.Override, "ended-before", -3600, "X Exercise");
        earlier.EndTimestamp = T.AddMinutes(-30);
        var later = Preset(StateSpanCategory.Override, "starts-after", 3600, "R Run");
        await UpsertInOrderAsync([kept, earlier, later]);

        var copies = await _repository.GetAllCopiesAsync(StateSpanCategory.Override, T.AddMinutes(-2), to: null);

        copies.Select(c => c.OriginalId).Should().Equal("treatment-1", "starts-after");
    }

    [Fact]
    public async Task AGroupStoredWithAClosedPrimaryAndAnOpenCopy_IsRepairedOnce()
    {
        await StoreSupersededPrimaryAsync(copyEnd: null);

        (await _dedup.RepairStateSpanPrimariesAsync()).Should().Be(1);

        var active = await _repository.GetActiveAtAsync(
            StateSpanCategory.PumpMode, PumpModeState.Automatic.ToString(), T.AddMinutes(5));
        active.Should().NotBeNull();
        active!.OriginalId.Should().Be("pm-open");

        var linksBefore = await LinksAsync();
        (await _dedup.RepairStateSpanPrimariesAsync()).Should().Be(0);
        (await LinksAsync()).Should().BeEquivalentTo(linksBefore);
    }

    [Fact]
    public async Task RepairStateSpanPrimaries_LeavesAHealthyTenantAlone()
    {
        await UpsertInOrderAsync([PumpMode("pm-first", 0), PumpMode("pm-repeat", 10)]);
        var linksBefore = await LinksAsync();

        (await _dedup.RepairStateSpanPrimariesAsync()).Should().Be(0);
        (await LinksAsync()).Should().BeEquivalentTo(linksBefore);
    }

    [Fact]
    public async Task AClosedGroupStartedBeforeTheRepairHorizon_IsNotTouched()
    {
        await StoreSupersededPrimaryAsync(copyEnd: T.AddHours(1));
        var linksBefore = await LinksAsync();

        (await _dedup.RepairStateSpanPrimariesAsync()).Should().Be(0);
        (await LinksAsync()).Should().BeEquivalentTo(linksBefore);
    }

    [Fact]
    public async Task AClosedGroupStartedWithinTheRepairHorizon_IsRepaired()
    {
        var (_, copy) = await StoreSupersededPrimaryAsync(
            copyEnd: DateTime.UtcNow.AddMinutes(-5), start: DateTime.UtcNow.AddHours(-1));

        (await _dedup.RepairStateSpanPrimariesAsync()).Should().Be(1);
        (await LinksAsync()).Should().ContainSingle(l => l.IsPrimary).Which.RecordId.Should().Be(copy.Id);
    }

    [Fact]
    public async Task APrimaryWhoseSupersedingCopyWasDeleted_IsNotFlaggedForRepair()
    {
        var (closed, copy) = await StoreSupersededPrimaryAsync(copyEnd: null, start: DateTime.UtcNow.AddHours(-1));
        var row = await _context.StateSpans.SingleAsync(s => s.Id == copy.Id);
        row.DeletedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        (await DuplicateReconciler.MisplacedStateSpanPrimaries(_context, DateTime.UtcNow - DuplicateReconciler.StateSpanRepairHorizon)
                .ToListAsync())
            .Should().BeEmpty("the group's only live member is {0}, its primary", closed.Id);
    }

    /// <summary>
    /// A group stored the way linking left it before the survivor rule: the earlier copy primary and
    /// closed by the later copy, which ends at <paramref name="copyEnd"/>.
    /// </summary>
    private async Task<(StateSpanEntity Closed, StateSpanEntity Copy)> StoreSupersededPrimaryAsync(
        DateTime? copyEnd, DateTime? start = null)
    {
        var closed = StateSpanMapper.ToEntity(PumpMode("pm-closed", 0));
        var copy = StateSpanMapper.ToEntity(PumpMode("pm-open", 10));
        if (start is { } at)
        {
            closed.StartTimestamp = at;
            copy.StartTimestamp = at.AddSeconds(10);
        }
        closed.EndTimestamp = copy.StartTimestamp;
        closed.SupersededById = copy.Id;
        copy.EndTimestamp = copyEnd;
        _context.StateSpans.AddRange(closed, copy);
        var canonicalId = Guid.CreateVersion7();
        _context.LinkedRecords.AddRange(
            Link(canonicalId, closed, isPrimary: true),
            Link(canonicalId, copy, isPrimary: false));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return (closed, copy);
    }

    private static LinkedRecordEntity Link(Guid canonicalId, StateSpanEntity span, bool isPrimary) => new()
    {
        Id = Guid.CreateVersion7(),
        CanonicalId = canonicalId,
        RecordType = RecordTypeKeys.Key(RecordType.StateSpan),
        RecordId = span.Id,
        SourceTimestamp = new DateTimeOffset(span.StartTimestamp, TimeSpan.Zero).ToUnixTimeMilliseconds(),
        DataSource = span.Source!,
        IsPrimary = isPrimary,
    };

    private async Task<List<(Guid RecordId, bool IsPrimary)>> LinksAsync() =>
        (await _context.LinkedRecords.AsNoTracking()
            .Select(lr => new { lr.RecordId, lr.IsPrimary })
            .ToListAsync())
        .Select(l => (l.RecordId, l.IsPrimary))
        .ToList();
}
