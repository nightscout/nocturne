using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

public class DeviceStatusDecomposerOverrideSpanTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime T0 = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;
    private readonly DeviceStatusDecomposer _decomposer;
    private readonly List<(string Action, object? Id, DateTime? End)> _sent = [];

    public DeviceStatusDecomposerOverrideSpanTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _spans = new StateSpanRepository(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
            NullLogger<StateSpanRepository>.Instance,
            new SubscribersPublisher(new StateSpanRecordChangeSubscriber(RecordingBroadcast())));

        _decomposer = DeviceStatusDecomposerDoubles.Build(
            aps: MicrosecondPrecision<IApsSnapshotRepository>.Wrap(new ApsSnapshotRepository(
                new TestNocturneDbContextFactory(_context), new SystemAuditContext(),
                NullLogger<ApsSnapshotRepository>.Instance)),
            stateSpans: new StateSpanService(
                MicrosecondPrecision<IStateSpanRepository>.Wrap(_spans), NullLogger<StateSpanService>.Instance));
    }

    private ISignalRBroadcastService RecordingBroadcast()
    {
        static object? Prop(object payload, string name) => payload.GetType().GetProperty(name)!.GetValue(payload);
        void Send(string action, object payload)
        {
            var doc = (StateSpan)Prop(payload, "doc")!;
            _sent.Add((action, doc.Id, doc.EndTimestamp));
        }

        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((_, payload) => Send("create", payload)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((_, payload) => Send("update", payload)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageDeleteAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((_, payload) => _sent.Add(("delete", Prop(payload, "id"), null))).Returns(Task.CompletedTask);
        return broadcast.Object;
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    // Whole milliseconds, since Mills carries no finer precision.
    private static DateTime At(int slot) => T0.AddMinutes(5 * slot).AddSeconds(12).AddMilliseconds(345);

    private static DeviceStatus Snapshot(
        int slot, string? overrideName, double? duration = null, double multiplier = 0.8) => new()
        {
            Id = $"ds-{slot}",
            Mills = new DateTimeOffset(At(slot)).ToUnixTimeMilliseconds(),
            CreatedAt = At(slot).AddSeconds(13).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Device = "loop://iPhone",
            Loop = new LoopStatus(),
            Override = overrideName is null
            ? new OverrideStatus { Active = false }
            : new OverrideStatus
            {
                Active = true,
                Name = overrideName,
                Multiplier = multiplier,
                Duration = duration,
                CurrentCorrectionRange = new CorrectionRange { MinValue = 100 + slot, MaxValue = 120 },
            },
        };

    /// <summary>A snapshot whose override restates its full duration from the status time.</summary>
    private static DeviceStatus Restating(int slot, double duration)
    {
        var ds = Snapshot(slot, "Exercise", duration);
        ds.Override!.Timestamp = At(slot).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        return ds;
    }

    private static List<DeviceStatus> ExerciseThenSleep() =>
    [
        Snapshot(0, "Exercise"), Snapshot(1, "Exercise"), Snapshot(2, "Exercise"), Snapshot(3, "Exercise"),
        Snapshot(4, null), Snapshot(5, null),
        Snapshot(6, "Sleep"), Snapshot(7, "Sleep"),
    ];

    private static List<DeviceStatus> Ordered(List<DeviceStatus> statuses, bool newestFirst)
    {
        if (newestFirst)
            statuses.Reverse();
        return statuses;
    }

    private async Task DecomposeEachAsync(IEnumerable<DeviceStatus> statuses)
    {
        foreach (var ds in statuses)
            await _decomposer.DecomposeBatchAsync([ds], null, WriteOrigin.Live);
    }

    private async Task<List<StateSpan>> OverrideSpansAsync() =>
        (await _spans.GetStateSpansAsync(category: StateSpanCategory.Override, descending: false)).ToList();

    private Task<StateSpan> TreatmentOverrideAsync(int slot, string reason, double factor, int? endSlot = null)
    {
        var metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
            ["reason"] = reason,
            ["insulinNeedsScaleFactor"] = factor,
            ["enteredBy"] = "Loop",
        };
        if (endSlot is { } last)
            metadata[StateSpanMetadataExtensions.UploadedDurationKey] = (At(last) - At(slot)).TotalMinutes;
        else
            metadata["durationType"] = "indefinite";

        return _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = At(slot),
            EndTimestamp = endSlot is { } end ? At(end) : null,
            Source = "Loop",
            OriginalId = $"treatment-{slot}",
            Metadata = metadata,
        }, WriteOrigin.Live);
    }

    [Fact]
    public async Task DecomposeAsync_AStatusThatEndsAnOverride_SendsItsEnd()
    {
        await _decomposer.DecomposeBatchAsync([Snapshot(0, "Exercise")], null, WriteOrigin.Live);
        _sent.Clear();

        await _decomposer.DecomposeBatchAsync([Snapshot(3, null)], null, WriteOrigin.Live);

        _sent.Should().Equal(("update", "ds-0", At(3)));
    }

    /// <summary>
    /// Loop's treatment copy of an override starts first and is the one shown. A status ends only its own hidden copy,
    /// and the shown one ends with it.
    /// </summary>
    [Fact]
    public async Task DecomposeAsync_AStatusThatEndsTheHiddenCopyOfALoopOverride_SendsTheShownCopysEnd_AndDeletesTheHiddenOne()
    {
        await TreatmentOverrideAsync(0, "E Exercise", 0.8);
        await _decomposer.DecomposeBatchAsync([Snapshot(1, "Exercise")], null, WriteOrigin.Live);
        var seeded = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        seeded.Values.Should().HaveCount(2).And.OnlyContain(s => s.EndTimestamp == null);
        await DuplicateGroups.LinkAsync(
            _context, RecordType.StateSpan, seeded["treatment-0"].Id, seeded["ds-1"].Id);
        _sent.Clear();

        await _decomposer.DecomposeBatchAsync([Snapshot(3, null)], null, WriteOrigin.Live);

        _sent.Should().Equal(("update", "treatment-0", At(3)), ("delete", "ds-1", null));
        var stored = await _context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        stored.Values.Should().HaveCount(2).And.OnlyContain(s => s.EndTimestamp == At(3));
    }

    [Fact]
    public async Task DecomposeAsync_IndefiniteOverride_IsOneOpenSpan()
    {
        await DecomposeEachAsync(Enumerable.Range(0, 6).Select(i => Snapshot(i, "Exercise")));

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_InactiveThenDifferentOverride_EndsAndOpensSpans(bool newestFirst)
    {
        await DecomposeEachAsync(Ordered(ExerciseThenSleep(), newestFirst));

        var spans = await OverrideSpansAsync();
        spans.Should().HaveCount(2);
        spans[0].StartTimestamp.Should().Be(At(0));
        spans[0].EndTimestamp.Should().Be(At(4));
        spans[1].StartTimestamp.Should().Be(At(6));
        spans[1].EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_OverrideAThenB_EndsAWhereBStarts(bool newestFirst)
    {
        await DecomposeEachAsync(Ordered(
            [Snapshot(0, "Exercise"), Snapshot(1, "Exercise"), Snapshot(2, "Sleep"), Snapshot(3, "Sleep")],
            newestFirst));

        var spans = await OverrideSpansAsync();
        spans.Should().HaveCount(2);
        spans[0].EndTimestamp.Should().Be(At(2));
        spans[1].StartTimestamp.Should().Be(At(2));
        spans[1].EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_UploadGapWithoutContraryObservation_StaysOneSpan(bool newestFirst)
    {
        await DecomposeEachAsync(Ordered(
            [Snapshot(0, "Exercise"), Snapshot(1, "Exercise"), Snapshot(2000, "Exercise")], newestFirst));

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_UploadGapWithInactiveSnapshot_EndsSpanThere(bool newestFirst)
    {
        await DecomposeEachAsync(Ordered(
            [Snapshot(0, "Exercise"), Snapshot(100, null), Snapshot(200, "Exercise")], newestFirst));

        var spans = await OverrideSpansAsync();
        spans.Select(s => (s.StartTimestamp, s.EndTimestamp)).Should().Equal(
            (At(0), At(100)),
            (At(200), (DateTime?)null));
    }

    [Fact]
    public async Task DecomposeAsync_Repeated_ChangesNothing()
    {
        await DecomposeEachAsync(ExerciseThenSleep());
        var first = await OverrideSpansAsync();

        await DecomposeEachAsync(ExerciseThenSleep());
        await DecomposeEachAsync(Ordered(ExerciseThenSleep(), newestFirst: true));

        (await OverrideSpansAsync()).Select(s => (s.StartTimestamp, s.EndTimestamp))
            .Should().Equal(first.Select(s => (s.StartTimestamp, s.EndTimestamp)));
    }

    [Fact]
    public async Task DecomposeBatchAsync_AnyOrder_YieldsOneSpanPerPeriod()
    {
        var inOrder = ExerciseThenSleep();
        var shuffled = new[] { 3, 6, 0, 5, 7, 1, 4, 2 }.Select(i => inOrder[i]).ToList();

        await _decomposer.DecomposeBatchAsync(shuffled, source: null, WriteOrigin.Live);
        await _decomposer.DecomposeBatchAsync(shuffled, source: null, WriteOrigin.Live);

        var spans = await OverrideSpansAsync();
        spans.Should().HaveCount(2);
        spans[0].StartTimestamp.Should().Be(At(0));
        spans[0].EndTimestamp.Should().Be(At(4));
        spans[1].StartTimestamp.Should().Be(At(6));
    }

    [Fact]
    public async Task DecomposeBatchAsync_OlderPageBehindNewer_ExtendsNewerSpanBackward()
    {
        var statuses = Enumerable.Range(0, 8).Select(i => Snapshot(i, "Exercise")).ToList();

        await _decomposer.DecomposeBatchAsync(statuses[4..], source: null, WriteOrigin.Live);
        await _decomposer.DecomposeBatchAsync(statuses[..4], source: null, WriteOrigin.Live);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_OverrideWithDuration_EndsAtDeclaredEndOrCancel()
    {
        // Loop reports the remaining duration, so each snapshot declares the same end.
        await DecomposeEachAsync(
        [
            Snapshot(0, "Pre-Meal", duration: 3600), Snapshot(1, "Pre-Meal", duration: 3300),
            Snapshot(2, "Pre-Meal", duration: 3000),
        ]);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.EndTimestamp.Should().Be(At(0).AddHours(1));

        await _decomposer.DecomposeBatchAsync([Snapshot(3, null)], null, WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.EndTimestamp.Should().Be(At(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task DecomposeAsync_RestatedWithMovingStart_EndsAtLastDeclaredEnd(bool? newestFirst)
    {
        var statuses = Enumerable.Range(0, 4).Select(i => Restating(i, 1800)).ToList();

        if (newestFirst is null)
            await _decomposer.DecomposeBatchAsync(statuses, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(Ordered(statuses, newestFirst.Value));

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().Be(At(3).AddMinutes(30));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_RestatedAtTheInstantTheSpanEnded_ExtendsThatSpanInsteadOfOpeningAnother(bool batch)
    {
        List<DeviceStatus> statuses = [Restating(0, 300), Restating(1, 1800)];

        if (batch)
            await _decomposer.DecomposeBatchAsync(statuses, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().Be(At(1).AddMinutes(30));
    }

    [Fact]
    public async Task DecomposeAsync_RestatedWithEarlierDeclaredEnd_DoesNotShortenSpan()
    {
        await DecomposeEachAsync([Restating(0, 3600), Restating(1, 600)]);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.EndTimestamp.Should().Be(At(0).AddHours(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_RestatedWithoutDuration_LeavesSpanOpen(bool batch)
    {
        var restated = Restating(1, 0);
        restated.Override!.Duration = null;
        List<DeviceStatus> statuses = [Restating(0, 1800), restated];

        if (batch)
            await _decomposer.DecomposeBatchAsync(statuses, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_RestatedPastContraryStatus_ExtendsOnlyToIt()
    {
        await _decomposer.DecomposeBatchAsync([Snapshot(3, null)], null, WriteOrigin.Live);

        await DecomposeEachAsync([Restating(0, 600), Restating(1, 3600)]);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.EndTimestamp.Should().Be(At(3));
    }

    [Fact]
    public async Task DecomposeAsync_RestatedPastNextSpan_ExtendsOnlyToItsStart()
    {
        _context.StateSpans.Add(StateSpanMapper.ToEntity(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = At(3),
            Source = "loop://iPhone",
            OriginalId = "later",
            Metadata = new Dictionary<string, object> { ["name"] = "Other" },
        }));
        await _context.SaveChangesAsync();

        await DecomposeEachAsync([Restating(0, 600), Restating(1, 3600)]);

        (await OverrideSpansAsync()).Single(s => s.Metadata.TryReadString("name") == "Exercise")
            .EndTimestamp.Should().Be(At(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_RestatedPastOtherDevicesSpan_ExtendsToDeclaredEnd(bool batch)
    {
        _context.StateSpans.Add(StateSpanMapper.ToEntity(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = At(3),
            EndTimestamp = At(4),
            Source = "loop://iPad",
            OriginalId = "other-device",
            Metadata = new Dictionary<string, object> { ["name"] = "Other" },
        }));
        await _context.SaveChangesAsync();

        List<DeviceStatus> statuses = [Restating(0, 600), Restating(1, 3600)];

        if (batch)
            await _decomposer.DecomposeBatchAsync(statuses, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        (await OverrideSpansAsync()).Single(s => s.Metadata.TryReadString("name") == "Exercise")
            .EndTimestamp.Should().Be(At(1).AddHours(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_RestatedPastTreatmentOfSameOverride_ExtendsToDeclaredEnd(bool batch)
    {
        await TreatmentOverrideAsync(3, "Exercise", 0.8);
        List<DeviceStatus> statuses = [Restating(0, 600), Restating(1, 3600), Restating(4, 3600)];

        if (batch)
            await _decomposer.DecomposeBatchAsync(statuses, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        var spans = await OverrideSpansAsync();
        var uploader = spans.Should().ContainSingle(s => s.Source == "loop://iPhone").Subject;
        uploader.StartTimestamp.Should().Be(At(0));
        uploader.EndTimestamp.Should().Be(At(4).AddHours(1));
        spans.Single(s => s.Source == "Loop").EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_RestatedBehindConflictAtSameInstant_DoesNotCrossIt(bool batch)
    {
        var restated = Restating(1, 3600);
        restated.Id = "ds-1b";
        List<DeviceStatus> statuses = [Restating(0, 1800), Snapshot(1, "Sleep"), restated];

        if (batch)
            await _decomposer.DecomposeBatchAsync(statuses, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        (await OverrideSpansAsync()).Select(s => (s.Metadata.TryReadString("name"), s.StartTimestamp, s.EndTimestamp))
            .Should().Equal(("Exercise", At(0), (DateTime?)At(1)), ("Sleep", At(1), (DateTime?)null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_SnapshotsOfTreatmentOverride_LeaveTreatmentOpen(bool newestFirst)
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);

        await DecomposeEachAsync(Ordered(
            Enumerable.Range(1, 5).Select(i => Snapshot(i, "Night", multiplier: 0.9)).ToList(), newestFirst));

        var spans = await OverrideSpansAsync();
        spans.Single(s => s.Source == "Loop").EndTimestamp.Should().BeNull();
        spans.Single(s => s.Source == "loop://iPhone").StartTimestamp.Should().Be(At(1));
    }

    [Fact]
    public async Task DecomposeBatchAsync_TreatmentAndSnapshotsOfSameOverride_BothStayOpen()
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);
        var statuses = Enumerable.Range(1, 12).Select(i => Snapshot(i, "Night", multiplier: 0.9)).ToList();

        await _decomposer.DecomposeBatchAsync(statuses[6..], source: null, WriteOrigin.Live);
        await _decomposer.DecomposeBatchAsync(statuses[..6], source: null, WriteOrigin.Live);

        var spans = await OverrideSpansAsync();
        spans.Should().HaveCount(2).And.OnlyContain(s => s.EndTimestamp == null);
        spans.Single(s => s.Source == "loop://iPhone").StartTimestamp.Should().Be(At(1));
    }

    [Fact]
    public async Task DecomposeAsync_NewestFirstWithStaleOpenSpans_ExtendsNextSpan()
    {
        // A store written before spans were closed holds many open ones from the uploader.
        for (var i = 0; i < 12; i++)
        {
            _context.StateSpans.Add(StateSpanMapper.ToEntity(new StateSpan
            {
                Category = StateSpanCategory.Override,
                State = OverrideState.Custom.ToString(),
                StartTimestamp = At(-100 + i),
                Source = "loop://iPhone",
                OriginalId = $"stale-{i}",
                Metadata = new Dictionary<string, object> { ["name"] = "Other" },
            }));
        }
        await _context.SaveChangesAsync();

        await DecomposeEachAsync(Ordered(
            Enumerable.Range(1, 5).Select(i => Snapshot(i, "Night")).ToList(), newestFirst: true));

        var night = (await OverrideSpansAsync()).Where(s => s.Metadata.TryReadString("name") == "Night");
        night.Should().ContainSingle().Which.StartTimestamp.Should().Be(At(1));
    }

    [Fact]
    public async Task DecomposeAsync_InactiveSnapshotOverManyStaleOpenSpans_EndsEveryOne()
    {
        for (var i = 0; i < 25; i++)
        {
            _context.StateSpans.Add(StateSpanMapper.ToEntity(new StateSpan
            {
                Category = StateSpanCategory.Override,
                State = OverrideState.Custom.ToString(),
                StartTimestamp = At(-100 + i),
                Source = "loop://iPhone",
                OriginalId = $"stale-{i}",
                Metadata = new Dictionary<string, object> { ["name"] = "Night" },
            }));
        }
        await _context.SaveChangesAsync();

        await _decomposer.DecomposeBatchAsync([Snapshot(1, null)], null, WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().HaveCount(25).And.OnlyContain(s => s.EndTimestamp == At(1));
    }

    [Fact]
    public async Task DecomposeAsync_ActiveOverrideWithNoFields_IsOneOpenSpan()
    {
        var statuses = Enumerable.Range(1, 3).Select(i => Snapshot(i, "Night")).ToList();
        foreach (var ds in statuses)
            ds.Override = new OverrideStatus { Active = true };

        await DecomposeEachAsync(statuses);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(1));
        span.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_DifferentOverrideSnapshot_EndsTreatmentOverride()
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);

        await DecomposeEachAsync([Snapshot(1, "Night", multiplier: 0.9), Snapshot(5, "Exercise")]);

        (await OverrideSpansAsync()).Single(s => s.Source == "Loop").EndTimestamp.Should().Be(At(5));
    }

    [Fact]
    public async Task DecomposeAsync_SameOverrideFromAnotherUploader_EndsItsSpan()
    {
        var oldPhone = Snapshot(0, "Night");
        oldPhone.Device = "loop://Old iPhone";
        await _decomposer.DecomposeBatchAsync([oldPhone], null, WriteOrigin.Live);

        await _decomposer.DecomposeBatchAsync([Snapshot(5, "Night")], null, WriteOrigin.Live);

        var spans = await OverrideSpansAsync();
        spans.Single(s => s.Source == "loop://Old iPhone").EndTimestamp.Should().Be(At(5));
        spans.Single(s => s.Source == "loop://iPhone").EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeAsync_InactiveSnapshot_EndsOnlyTheSnapshotSpanAndLeavesTreatmentOpen()
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);

        await DecomposeEachAsync([Snapshot(1, "Night", multiplier: 0.9), Snapshot(5, null)]);

        var spans = await OverrideSpansAsync();
        spans.Single(s => s.Source == "Loop").EndTimestamp.Should().BeNull();
        spans.Single(s => s.Source == "loop://iPhone").EndTimestamp.Should().Be(At(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_StatusesInsideAndPastTreatmentOverrideWithDeclaredEnd_LeaveItEndingThere(bool batch)
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9, endSlot: 4);
        var statuses = new List<DeviceStatus>
        {
            Snapshot(1, null), Snapshot(2, "Night", multiplier: 0.9), Snapshot(3, null),
            Snapshot(5, null), Snapshot(6, "Night", multiplier: 0.9), Snapshot(7, null),
        };

        if (batch)
            await _decomposer.DecomposeBatchAsync(statuses, null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        (await OverrideSpansAsync()).Single(s => s.Source == "Loop").EndTimestamp.Should().Be(At(4));
    }

    [Fact]
    public async Task DecomposeAsync_FollowingTreatmentOverride_StillEndsThePreviousOne()
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);
        await DecomposeEachAsync([Snapshot(1, null), Snapshot(2, null)]);

        await TreatmentOverrideAsync(4, "E Exercise", 0.5);
        await DecomposeEachAsync([Snapshot(5, null), Snapshot(6, null)]);

        (await OverrideSpansAsync()).Where(s => s.Source == "Loop")
            .Select(s => (s.StartTimestamp, s.EndTimestamp))
            .Should().Equal((At(0), At(4)), (At(4), (DateTime?)null));
    }

    /// <summary>
    /// Loop 3.15 reports <c>active: false</c> on every loop cycle while an override runs, and the
    /// override only on a bolus decision (seen in production: Jogging at 21:03:53 for 90 minutes, an
    /// inactive status at 21:03:54, Jogging with 1546 s left at 22:08:07). The treatment states its
    /// own end, and Loop uploads it again with the actual duration when the override ends early.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeBatchAsync_InactiveLoopCycleInsideTreatmentOverrideWithDeclaredEnd_KeepsItsEnd(bool refold)
    {
        var start = At(0);
        var declaredEnd = start.AddMinutes(90);
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = start,
            EndTimestamp = declaredEnd,
            Source = "nightscout-connector",
            OriginalId = "treatment-jogging",
            Metadata = new Dictionary<string, object>
            {
                [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
                ["reason"] = "Jogging",
                ["insulinNeedsScaleFactor"] = 0.21,
                [StateSpanMetadataExtensions.UploadedDurationKey] = 90,
                ["enteredBy"] = "Loop",
            },
        }, WriteOrigin.Live);

        var nextCycle = Snapshot(0, null);
        nextCycle.Id = "ds-0-next-cycle";
        nextCycle.Mills = new DateTimeOffset(start.AddSeconds(1)).ToUnixTimeMilliseconds();
        var statuses = new List<DeviceStatus> { nextCycle, Snapshot(1, null), Snapshot(2, null), Snapshot(3, null) };

        if (refold)
            await _decomposer.DecomposeBatchAsync(statuses, null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        (await OverrideSpansAsync()).Should().ContainSingle(s => s.OriginalId == "treatment-jogging")
            .Which.EndTimestamp.Should().Be(declaredEnd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecomposeAsync_MultiplierEdits_SplitSnapshotSpansButNotTreatment(bool newestFirst)
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);

        await DecomposeEachAsync(Ordered([
            Snapshot(1, "Night", multiplier: 0.9), Snapshot(2, "Night", multiplier: 0.9),
            Snapshot(3, "Night", multiplier: 0.6), Snapshot(4, "Night", multiplier: 0.9),
        ], newestFirst));

        var spans = await OverrideSpansAsync();
        spans.Single(s => s.Source == "Loop").EndTimestamp.Should().BeNull();
        spans.Where(s => s.Source == "loop://iPhone")
            .Select(s => (s.StartTimestamp, s.EndTimestamp))
            .Should().Equal((At(1), At(3)), (At(3), At(4)), (At(4), (DateTime?)null));
    }

    [Fact]
    public async Task DecomposeBatchAsync_PageOfStatusesAtOneInstant_StillEndsAtLaterInactive()
    {
        var statuses = Enumerable.Range(0, 12).Select(i =>
        {
            var ds = Snapshot(0, "Exercise");
            ds.Id = $"same-instant-{i}";
            return ds;
        }).Append(Snapshot(1, null)).ToList();

        await _decomposer.DecomposeBatchAsync(statuses, source: null, WriteOrigin.Live);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.EndTimestamp.Should().Be(At(1));
    }

    [Fact]
    public async Task DeleteStoredAsync_StatusThatOpenedSpan_StartsSpanAtNextStatus()
    {
        await DecomposeEachAsync(Enumerable.Range(0, 4).Select(i => Snapshot(i, "Exercise")));

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(1));
        span.EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// The store ended the old phone's override at the iPhone's. A late iPhone status then ends it earlier, at
    /// the start it moves the iPhone's override back to, so the end is the status's and not the store's.
    /// </summary>
    [Fact]
    public async Task DeleteStoredAsync_StatusThatMovedASpanBack_LeavesTheEndItGaveAnotherUploadersSpan()
    {
        var oldPhone = Snapshot(5, "Exercise");
        oldPhone.Device = "loop://Old iPhone";
        await DecomposeEachAsync([Snapshot(10, "Sleep"), oldPhone]);
        var ended = (await OverrideSpansAsync()).Single(s => s.Source == "loop://Old iPhone");
        ended.EndTimestamp.Should().Be(At(10));
        ended.SupersededById.Should().NotBeNull();

        await DecomposeEachAsync([Snapshot(9, "Sleep")]);
        var spans = await OverrideSpansAsync();
        spans.Single(s => s.Source == "loop://iPhone").StartTimestamp.Should().Be(At(9));
        ended = spans.Single(s => s.Source == "loop://Old iPhone");
        ended.EndTimestamp.Should().Be(At(9));
        ended.SupersededById.Should().BeNull();

        await _decomposer.DeleteStoredAsync("ds-9", WriteOrigin.Live);

        spans = await OverrideSpansAsync();
        spans.Single(s => s.Source == "loop://iPhone").StartTimestamp.Should().Be(At(10));
        spans.Single(s => s.Source == "loop://Old iPhone").EndTimestamp.Should().Be(At(9));
    }

    /// <summary>
    /// A person extended the first override over a status that opened a span of its own, whose key the extended span
    /// cannot take. It goes on from the end of that span, and goes with its status when that span covers the rest.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteStoredAsync_NextStatusHasItsOwnSpan_StartsTheSpanWhereThatOneEnds(bool ownSpanEnds)
    {
        await DecomposeEachAsync(ownSpanEnds
            ? [Snapshot(0, "Exercise"), Snapshot(1, "Sleep"), Snapshot(2, null), Snapshot(3, null)]
            : [Snapshot(0, "Exercise"), Snapshot(1, "Sleep")]);
        await EndAtAsync("ds-0", At(6));

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        var spans = await OverrideSpansAsync();
        var own = spans.Should().ContainSingle(s => s.OriginalId == "ds-1").Subject;
        own.StartTimestamp.Should().Be(At(1));
        own.EndTimestamp.Should().Be(ownSpanEnds ? At(2) : null);
        spans.Should().HaveCount(ownSpanEnds ? 2 : 1);
        if (ownSpanEnds)
        {
            var extended = spans.Should().ContainSingle(s => s.OriginalId == "ds-2").Subject;
            extended.StartTimestamp.Should().Be(At(2));
            extended.EndTimestamp.Should().Be(At(6));
        }
    }

    [Fact]
    public async Task DeleteStoredAsync_StatusWithNoDevice_DoesNotGiveItsSpanToAnotherDevicesStatus()
    {
        var named = Snapshot(0, "Exercise");
        var unnamed = JsonSerializer.Deserialize<DeviceStatus>("""{"device":null}""")
            ?? throw new InvalidOperationException("the status did not deserialize");
        (unnamed.Id, unnamed.Mills, unnamed.CreatedAt) = (named.Id, named.Mills, named.CreatedAt);
        (unnamed.Loop, unnamed.Override) = (named.Loop, named.Override);
        unnamed.Device.Should().BeNull("the status names no device");
        await DecomposeEachAsync([unnamed, Snapshot(1, null)]);
        await EndAtAsync("ds-0", null);

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// A person extended the override over a later one, of another device's status or of a treatment, that has no
    /// status of this device. Moved into the time of that one, the extended span would end it while it runs.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task DeleteStoredAsync_LaterOverrideCoversTheNextStatus_LeavesThatOneAsItIs(bool ofAStatus, bool ends)
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise"), Snapshot(3, "Exercise"), Snapshot(5, "Exercise")]);
        if (ofAStatus)
        {
            var otherPhone = Snapshot(1, "Sleep");
            otherPhone.Device = "loop://Old iPhone";
            await DecomposeEachAsync([otherPhone]);
        }
        else
        {
            await TreatmentOverrideAsync(1, "Run", 0.5);
        }

        var later = ofAStatus ? "ds-1" : "treatment-1";
        await EndAtAsync("ds-0", At(6));
        await EndAtAsync(later, ends ? At(4) : null);

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        var spans = await OverrideSpansAsync();
        var covering = spans.Should().ContainSingle(s => s.OriginalId == later).Subject;
        covering.StartTimestamp.Should().Be(At(1));
        covering.EndTimestamp.Should().Be(ends ? At(4) : null);
        spans.Should().HaveCount(ends ? 2 : 1);
        if (ends)
        {
            var extended = spans.Should().ContainSingle(s => s.OriginalId == "ds-5").Subject;
            extended.StartTimestamp.Should().Be(At(5));
            extended.EndTimestamp.Should().Be(At(6));
        }
    }

    /// <summary>A person moved the start of the next status's own span later, so its key is taken and its time is not.</summary>
    [Fact]
    public async Task DeleteStoredAsync_NextStatusKeyIsTakenByASpanThatStartsLater_TakesTheStatusAfterIt()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise"), Snapshot(1, "Sleep"), Snapshot(2, "Sleep")]);
        await EndAtAsync("ds-0", At(6));
        await EndAtAsync("ds-1", At(4));
        (await _context.StateSpans.Where(s => s.LegacyId == "ds-1")
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.StartTimestamp, At(3)))).Should().Be(1);

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        (await OverrideSpansAsync()).Select(s => (s.OriginalId, s.StartTimestamp, s.EndTimestamp))
            .Should().Equal(("ds-2", At(2), (DateTime?)At(6)), ("ds-1", At(3), (DateTime?)At(4)));
    }

    private async Task EndAtAsync(string originalId, DateTime? end)
    {
        (await _context.StateSpans.Where(s => s.LegacyId == originalId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndTimestamp, end))).Should().Be(1);
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task DeleteStoredAsync_StatusInsideSpan_LeavesSpan()
    {
        await DecomposeEachAsync(Enumerable.Range(0, 4).Select(i => Snapshot(i, "Exercise")));

        await _decomposer.DeleteStoredAsync("ds-2", WriteOrigin.Live);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DeleteStoredAsync_OnlyStatusOfSpan_DeletesSpan()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise"), Snapshot(1, null)]);

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteStoredAsync_CountsTheSpanItDeletesAndNothingForOneItKeeps()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise"), Snapshot(1, null)]);

        var keepsSpan = await _decomposer.DeleteStoredAsync("ds-1", WriteOrigin.Live);
        var deletesSpan = await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        deletesSpan.Should().Be(keepsSpan + 1, "the span the delete took is one more record it deleted");
    }

    [Fact]
    public async Task DecomposeAsync_KeepsTheOverrideObjectLoopSent()
    {
        var inactive = Snapshot(0, null);
        inactive.Override!.Timestamp = "2026-11-16T19:49:17Z";
        var active = Snapshot(1, "Exercise");
        active.Override!.Timestamp = "2026-11-16T12:37:00Z";

        await DecomposeEachAsync([inactive, active]);

        var stored = _context.ApsSnapshots.OrderBy(a => a.Timestamp).Select(a => a.OverrideJson).ToList();
        stored[0].Should().Be("""{"timestamp":"2026-11-16T19:49:17Z","active":false}""");
        JsonNode.Parse(stored[1]!)!.AsObject().Select(p => p.Key)
            .Should().BeEquivalentTo("name", "timestamp", "active", "multiplier", "currentCorrectionRange");
    }

    [Fact]
    public async Task ReplaceAsync_OfAStatusStoredWithoutAnOverrideObject_StoresAnOverrideTheClientAdds()
    {
        await DecomposeEachAsync(Enumerable.Range(0, 2).Select(i => Snapshot(i, "Exercise")));
        foreach (var aps in _context.ApsSnapshots)
            aps.OverrideJson = null;
        await _context.SaveChangesAsync();

        var edited = Snapshot(0, "Exercise");
        edited.Override!.Timestamp = "2026-11-16T19:49:17Z";
        edited.Override.Name = "Sleep";
        await _decomposer.ReplaceAsync("ds-0", edited, WriteOrigin.Live);

        JsonNode.Parse(_context.ApsSnapshots.AsNoTracking().Single(a => a.LegacyId == "ds-0").OverrideJson!)!["name"]!
            .GetValue<string>().Should().Be("Sleep");
    }

    [Fact]
    public async Task ReplaceAsync_OfAStatusStoredWithoutAnOverrideObject_DoesNotStoreTheRebuiltOne()
    {
        await DecomposeEachAsync(Enumerable.Range(0, 2).Select(i => Snapshot(i, "Exercise", duration: 3600)));
        foreach (var aps in _context.ApsSnapshots)
            aps.OverrideJson = null;
        await _context.SaveChangesAsync();
        var projected = new DeviceStatus();
        DeviceStatusProjectionService.ProjectOverrideData(projected, (await OverrideSpansAsync()).Single());
        projected.Override!.Duration.Should().NotBeNull("the read rebuilds a duration Loop did not send");
        var edited = Snapshot(0, null);
        edited.Override = projected.Override;

        await _decomposer.ReplaceAsync("ds-0", edited, WriteOrigin.Live);

        _context.ApsSnapshots.AsNoTracking().Single(a => a.LegacyId == "ds-0").OverrideJson.Should().BeNull();
    }

    [Fact]
    public async Task ReplaceAsync_OpenerWithDifferentOverride_SplitsSpan()
    {
        await DecomposeEachAsync(Enumerable.Range(0, 4).Select(i => Snapshot(i, "Exercise")));

        await _decomposer.ReplaceAsync("ds-0", Snapshot(0, "Sleep"), WriteOrigin.Live);

        (await OverrideSpansAsync())
            .Select(s => (s.Metadata.TryReadString("name"), s.StartTimestamp, s.EndTimestamp))
            .Should().Equal(("Sleep", At(0), At(1)), ("Exercise", At(1), (DateTime?)null));
    }

    [Fact]
    public async Task ReplaceAsync_OpenerWithInactive_StartsSpanAtNextStatus()
    {
        await DecomposeEachAsync(Enumerable.Range(0, 4).Select(i => Snapshot(i, "Exercise")));

        await _decomposer.ReplaceAsync("ds-0", Snapshot(0, null), WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.StartTimestamp.Should().Be(At(1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ReplaceAsync_SameOverride_ChangesNothing(int slot)
    {
        await DecomposeEachAsync(Enumerable.Range(0, 4).Select(i => Snapshot(i, "Exercise")));
        var before = (await OverrideSpansAsync()).Should().ContainSingle().Subject;

        await _decomposer.ReplaceAsync($"ds-{slot}", Snapshot(slot, "Exercise"), WriteOrigin.Live);

        var after = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        (after.StartTimestamp, after.EndTimestamp).Should().Be((before.StartTimestamp, before.EndTimestamp));
    }

    [Fact]
    public async Task ReplaceAsync_StatusThatExtendedSpanBack_KeepsEarlierPeriod()
    {
        await DecomposeEachAsync(Ordered(
            Enumerable.Range(0, 4).Select(i => Snapshot(i, "Exercise")).ToList(), newestFirst: true));

        await _decomposer.ReplaceAsync("ds-3", Snapshot(3, "Sleep"), WriteOrigin.Live);

        (await OverrideSpansAsync())
            .Select(s => (s.Metadata.TryReadString("name"), s.StartTimestamp, s.EndTimestamp))
            .Should().Equal(("Exercise", At(0), At(3)), ("Sleep", At(3), (DateTime?)null));
    }

    [Fact]
    public async Task DecomposeAsync_TreatmentSourceEqualToDevice_StillMatchedAsTreatment()
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);
        var status = Snapshot(1, "Night", multiplier: 0.9);
        status.Device = "Loop";

        await _decomposer.DecomposeBatchAsync([status], null, WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().HaveCount(2).And.OnlyContain(s => s.EndTimestamp == null);
    }

    [Fact]
    public async Task DeleteStoredAsync_StatusAtTreatmentStartWithSameSource_LeavesTreatment()
    {
        await TreatmentOverrideAsync(0, "N Night", 0.9);
        var status = Snapshot(0, "Night", multiplier: 0.9);
        status.Device = "Loop";
        status.Override = null;
        await _decomposer.DecomposeBatchAsync([status], null, WriteOrigin.Live);

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.OriginalId.Should().Be("treatment-0");
    }

    /// <summary>
    /// The batch's own statuses that carry no override observation say nothing about it, however many
    /// follow the observation: the stored contrary status after them still ends the span.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_ManySilentStatusesAfterAnObservation_StillEndAtTheStoredContraryStatus()
    {
        await _decomposer.DecomposeBatchAsync([Snapshot(13, null)], null, WriteOrigin.Live);
        DeviceStatus Silent(int slot)
        {
            var status = Snapshot(slot, null);
            status.Override = null;
            return status;
        }

        await _decomposer.DecomposeBatchAsync(
            [Snapshot(0, "Exercise"), .. Enumerable.Range(1, 11).Select(Silent)], null, WriteOrigin.Live);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().Be(At(13));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DecomposeAsync_LongDeviceName_FoldsAsAShortOneDoes(bool batch, bool newestFirst)
    {
        var statuses = Ordered(ExerciseThenSleep(), newestFirst);
        foreach (var status in statuses)
            status.Device = LongDevice;

        if (batch)
            await _decomposer.DecomposeBatchAsync(statuses, null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(statuses);

        (await OverrideSpansAsync()).Select(s => (s.Source, s.StartTimestamp, s.EndTimestamp)).Should().Equal(
            (LongDevice[..50], At(0), At(4)),
            (LongDevice[..50], At(6), null));
    }

    [Fact]
    public async Task DeleteStoredAsync_LongDeviceName_MovesItsSpanToTheNextStatusThenDeletesIt()
    {
        List<DeviceStatus> statuses = [Snapshot(0, "Exercise"), Snapshot(1, "Exercise")];
        foreach (var status in statuses)
            status.Device = LongDevice;
        await DecomposeEachAsync(statuses);

        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.StartTimestamp.Should().Be(At(1));

        await _decomposer.DeleteStoredAsync("ds-1", WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().BeEmpty();
    }

    private static readonly string LongDevice = "loop://".PadRight(80, 'x');

    /// <summary>
    /// A status with no device reads every device's statuses, and a device's own statuses are still
    /// read beside it: another device's later statuses do not crowd out this device's contrary status.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_ObservationBesideOneWithNoDevice_StillEndsAtItsDevicesContraryStatus()
    {
        foreach (var slot in Enumerable.Range(1, 11))
        {
            var other = Snapshot(slot, null);
            other.Id = $"other-{slot}";
            other.Device = "loop://other";
            await _decomposer.DecomposeBatchAsync([other], null, WriteOrigin.Live);
        }

        await _decomposer.DecomposeBatchAsync([Snapshot(12, null)], null, WriteOrigin.Live);
        var deviceless = Snapshot(0, "Sleep");
        deviceless.Id = "deviceless-0";
        deviceless.Device = null!;

        await _decomposer.DecomposeBatchAsync([Snapshot(0, "Exercise"), deviceless], null, WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().ContainSingle(s => s.Source == "loop://iPhone")
            .Which.EndTimestamp.Should().Be(At(12));
    }

    /// <summary>The delete, with the mark a person's request leaves on it, which the system's own does not.</summary>
    private async Task DeleteAsAPersonAsync(string id)
    {
        (await _spans.DeleteStateSpanAsync(id, WriteOrigin.Live)).Should().NotBeEmpty();
        await _context.StateSpans.IgnoreQueryFilters().Where(s => s.LegacyId == id && s.DeletedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty), true));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 7200.0)]
    [InlineData(true, 7200.0)]
    public async Task AnOverrideAPersonDeleted_IsNotOpenedAgainByTheStatusesThatStillReportIt(bool batch, double? duration)
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise", duration), Snapshot(1, "Exercise", duration)]);
        await DeleteAsAPersonAsync("ds-0");

        var later = new[] { 0, 1, 2, 3, 4 }.Select(slot => Snapshot(slot, "Exercise", duration)).ToList();
        if (batch)
            await _decomposer.DecomposeBatchAsync(later, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(later);

        (await OverrideSpansAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, 1.0)]
    [InlineData("Sleep", 0.8)]
    [InlineData("Exercise", 0.5)]
    public async Task AnOverrideAPersonDeleted_OpensWhenItStartsAgainAfterAContraryStatus(string? between, double multiplier)
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise"), Snapshot(1, "Exercise")]);
        await DeleteAsAPersonAsync("ds-0");

        await DecomposeEachAsync(
            [Snapshot(2, "Exercise"), Snapshot(3, between, multiplier: multiplier), Snapshot(4, "Exercise"), Snapshot(5, "Exercise")]);

        var spans = await OverrideSpansAsync();
        spans[^1].StartTimestamp.Should().Be(At(4));
        spans[^1].EndTimestamp.Should().BeNull();
        spans.Should().HaveCount(between is null ? 1 : 2);
    }

    [Fact]
    public async Task AnOverrideAPersonDeleted_LeavesAnotherOneToOpen()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise"), Snapshot(1, "Exercise")]);
        await DeleteAsAPersonAsync("ds-0");

        await DecomposeEachAsync([Snapshot(2, "Sleep")]);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.StartTimestamp.Should().Be(At(2));
    }

    [Fact]
    public async Task AnOverrideAPersonDeleted_OpensWhenItIsReportedPastItsDeclaredEnd()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise", duration: 600), Snapshot(1, "Exercise", duration: 300)]);
        await DeleteAsAPersonAsync("ds-0");

        await DecomposeEachAsync([Snapshot(2, "Exercise", duration: 1), Snapshot(4, "Exercise", duration: 600)]);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.StartTimestamp.Should().Be(At(4));
    }

    [Fact]
    public async Task AnOverrideAPersonDeleted_StaysDeletedWhileEachStatusMovesItsDeclaredEnd()
    {
        await DecomposeEachAsync([Restating(0, 600)]);
        await DeleteAsAPersonAsync("ds-0");

        await DecomposeEachAsync(Enumerable.Range(1, 6).Select(slot => Restating(slot, 600)));

        (await OverrideSpansAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOverrideAPersonDeleted_IsNotOpenedByItsOlderStatusesThatArriveLate(bool batch)
    {
        await DecomposeEachAsync([Snapshot(6, "Exercise"), Snapshot(7, "Exercise")]);
        await DeleteAsAPersonAsync("ds-6");

        var older = Enumerable.Range(0, 6).Select(slot => Snapshot(slot, slot < 2 ? "Sleep" : "Exercise")).Reverse().ToList();
        if (batch)
            await _decomposer.DecomposeBatchAsync(older, source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync(older);

        var span = (await OverrideSpansAsync()).Should().ContainSingle().Subject;
        span.StartTimestamp.Should().Be(At(0));
        span.EndTimestamp.Should().Be(At(2));
    }

    [Fact]
    public async Task AnOverrideAPersonDeleted_DoesNotHoldBackAnotherDevicesOwn()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise")]);
        await DeleteAsAPersonAsync("ds-0");

        var other = Snapshot(1, "Exercise");
        other.Device = "loop://iPad";
        await _decomposer.DecomposeBatchAsync([Snapshot(2, "Exercise"), other], source: null, WriteOrigin.Live);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.StartTimestamp.Should().Be(At(1));
    }

    [Fact]
    public async Task AnOverrideTheSystemDeleted_IsOpenedAgainByTheNextStatus()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise")]);
        (await _spans.DeleteStateSpanAsync("ds-0", WriteOrigin.Live)).Should().ContainSingle();

        await DecomposeEachAsync([Snapshot(1, "Exercise")]);

        (await OverrideSpansAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task AnOverrideWhoseStatusAClientDeleted_IsOpenedAgainByTheNextStatus()
    {
        await DecomposeEachAsync([Snapshot(0, "Exercise")]);
        await DeleteAsAPersonAsync("ds-0");
        await _decomposer.DeleteStoredAsync("ds-0", WriteOrigin.Live);

        await DecomposeEachAsync([Snapshot(1, "Exercise")]);

        (await OverrideSpansAsync()).Should().ContainSingle().Which.StartTimestamp.Should().Be(At(1));
    }

    /// <summary>
    /// Loop reports the override of its treatment only on a bolus decision, and none on the cycles between.
    /// </summary>
    [Fact]
    public async Task ATreatmentOverrideAPersonDeleted_IsNotOpenedByTheStatusesThatReportIt()
    {
        await TreatmentOverrideAsync(0, "E Exercise", 0.8, endSlot: 6);
        await DeleteAsAPersonAsync("treatment-0");

        await DecomposeEachAsync([Snapshot(1, "Exercise"), Snapshot(2, null), Snapshot(3, "Exercise")]);
        (await OverrideSpansAsync()).Should().BeEmpty();

        await DecomposeEachAsync([Snapshot(8, "Exercise")]);
        (await OverrideSpansAsync()).Should().ContainSingle().Which.StartTimestamp.Should().Be(At(8));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIndefiniteTreatmentOverrideAPersonDeleted_HoldsBackNoStatusPastTheNextTreatmentOverride(bool batch)
    {
        await TreatmentOverrideAsync(0, "E Exercise", 0.8);
        await DeleteAsAPersonAsync("treatment-0");
        await DecomposeEachAsync([Snapshot(1, "Exercise")]);
        (await OverrideSpansAsync()).Should().BeEmpty();

        await TreatmentOverrideAsync(2, "S Sleep", 0.9, endSlot: 4);
        if (batch)
            await _decomposer.DecomposeBatchAsync([Snapshot(1, "Exercise"), Snapshot(6, "Exercise")], source: null, WriteOrigin.Live);
        else
            await DecomposeEachAsync([Snapshot(6, "Exercise")]);

        (await OverrideSpansAsync()).Select(s => s.StartTimestamp).Should().Equal(At(2), At(6));
    }

    [Fact]
    public async Task AnOverrideAPersonDeleted_StaysDeletedWhenItsStatusesAreOfAnOpenApsApp_OrSayNothingOfIt()
    {
        var active = new OverrideStatus { Active = true, Name = "Exercise" };
        await DecomposeEachAsync([OpenAps(0, active)]);
        await DeleteAsAPersonAsync("ds-0");

        await DecomposeEachAsync([OpenAps(1, active), OpenAps(2, new OverrideStatus()), OpenAps(3, active)]);

        (await OverrideSpansAsync()).Should().BeEmpty();
    }

    private static DeviceStatus OpenAps(int slot, OverrideStatus reported)
    {
        var status = Snapshot(slot, "Exercise");
        status.Loop = null;
        status.OpenAps = new OpenApsStatus();
        status.Override = reported;
        return status;
    }

    /// <summary>A client that edits a status sends back what it read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceAsync_OfAnOpenApsStatusAsItWasRead_KeepsTheOverrideItSent(bool deleted)
    {
        await DecomposeEachAsync(
            [.. Enumerable.Range(0, 2).Select(slot => OpenAps(slot, new OverrideStatus { Active = true, Name = "Exercise" }))]);
        if (deleted)
            await DeleteAsAPersonAsync("ds-0");
        var id = deleted ? "ds-0" : "ds-1";
        var row = await _context.ApsSnapshots.AsNoTracking().SingleAsync(a => a.LegacyId == id);
        var read = DeviceStatusProjectionService.ProjectFromSnapshots(
            ApsSnapshotMapper.ToDomainModel(row), null, null, (await OverrideSpansAsync()).SingleOrDefault(), null);

        await _decomposer.ReplaceAsync(id, read, WriteOrigin.Live);
        await DecomposeEachAsync([OpenAps(2, new OverrideStatus { Active = true, Name = "Exercise" })]);

        (await _context.ApsSnapshots.AsNoTracking().SingleAsync(a => a.LegacyId == id)).OverrideJson.Should().Be(row.OverrideJson);
        (await OverrideSpansAsync()).Should().HaveCount(deleted ? 0 : 1);
    }
}
