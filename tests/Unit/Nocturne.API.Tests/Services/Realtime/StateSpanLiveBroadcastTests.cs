using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Unit.Services.Realtime;

/// <summary>
/// A state span written through each kind of writer reaches the realtime broadcast from the one
/// subscriber of the repository's record changes: a live write sends it, a backfill sends nothing.
/// </summary>
public sealed class StateSpanLiveBroadcastTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime T0 = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly StateSpanRepository _spans;
    private readonly StateSpanService _service;

    public StateSpanLiveBroadcastTests()
    {
        _broadcast.Setup(b => b.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>())).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageUpdateAsync(It.IsAny<string>(), It.IsAny<object>())).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageDeleteAsync(It.IsAny<string>(), It.IsAny<object>())).Returns(Task.CompletedTask);

        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _spans = new StateSpanRepository(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
            NullLogger<StateSpanRepository>.Instance,
            new SubscribersPublisher(new StateSpanRecordChangeSubscriber(_broadcast.Object)));
        _service = new StateSpanService(_spans, NullLogger<StateSpanService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private static StateSpan Override(string originalId = "ov-1") => new()
    {
        Category = StateSpanCategory.Override,
        State = "Custom",
        StartTimestamp = T0,
        Source = "connector",
        OriginalId = originalId,
    };

    private static Activity Exercise(string id, DateTime at) => new()
    {
        Id = id,
        Type = "Exercise",
        Duration = 30,
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
    };

    private static bool IsSpanOf(object payload, string category) =>
        (string)payload.GetType().GetProperty("colName")!.GetValue(payload)! == category
        && (string)payload.GetType().GetProperty("recordType")!.GetValue(payload)! == StateSpanBroadcast.RecordType;

    private void CreateWasSentOnce(string category) =>
        _broadcast.Verify(b => b.BroadcastStorageCreateAsync(category, It.Is<object>(p => IsSpanOf(p, category))), Times.Once);

    [Fact]
    public async Task A_live_span_written_through_the_service_is_sent_to_the_care_category()
    {
        await _service.UpsertStateSpanAsync(Override(), WriteOrigin.Live);

        CreateWasSentOnce(RealtimeCategories.Care);
    }

    [Fact]
    public async Task A_backfill_span_written_through_the_service_is_sent_nowhere()
    {
        await _service.UpsertStateSpanAsync(Override(), WriteOrigin.Backfill);

        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_pump_mode_span_is_sent_to_the_device_category()
    {
        await _service.UpsertStateSpanAsync(
            new StateSpan { Category = StateSpanCategory.PumpMode, State = "Suspended", StartTimestamp = T0, OriginalId = "pm-1" },
            WriteOrigin.Live);

        CreateWasSentOnce(RealtimeCategories.Device);
    }

    [Fact]
    public async Task A_span_the_controller_creates_is_sent_once()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.FullAccess };
        var controller = new StateSpansController(_service)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };

        var result = await controller.CreateStateSpan(new CreateStateSpanRequest
        {
            Category = StateSpanCategory.Override,
            State = "Custom",
            StartMills = new DateTimeOffset(T0).ToUnixTimeMilliseconds(),
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        CreateWasSentOnce(RealtimeCategories.Care);
    }

    [Fact]
    public async Task A_span_the_controller_deletes_is_sent_as_deleted()
    {
        var created = await _service.UpsertStateSpanAsync(Override(), WriteOrigin.Backfill);
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.FullAccess };
        var controller = new StateSpansController(_service)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };

        await controller.DeleteStateSpan(created.Id!);

        _broadcast.Verify(
            b => b.BroadcastStorageDeleteAsync(RealtimeCategories.Care, It.Is<object>(p => IsSpanOf(p, RealtimeCategories.Care))),
            Times.Once);
    }

    [Fact]
    public async Task An_update_that_moves_a_span_between_broadcast_categories_deletes_it_from_the_old_one()
    {
        var created = await _service.UpsertStateSpanAsync(Override(), WriteOrigin.Backfill);
        var moved = Override();
        moved.Id = created.Id;
        moved.Category = StateSpanCategory.PumpMode;
        moved.State = "Suspended";

        await _service.UpdateStateSpanAsync(created.Id!, moved, WriteOrigin.Live);

        _broadcast.Verify(
            b => b.BroadcastStorageDeleteAsync(RealtimeCategories.Care, It.Is<object>(p => IsSpanOf(p, RealtimeCategories.Care))),
            Times.Once);
        _broadcast.Verify(
            b => b.BroadcastStorageUpdateAsync(RealtimeCategories.Device, It.Is<object>(p => IsSpanOf(p, RealtimeCategories.Device))),
            Times.Once);
    }

    [Fact]
    public async Task A_span_an_activity_write_creates_is_sent_when_live_and_not_when_backfilled()
    {
        var activity = Exercise("act-1", T0);

        await _service.CreateActivitiesAsync([activity], WriteOrigin.Backfill);
        _broadcast.VerifyNoOtherCalls();

        await _service.CreateActivitiesAsync([Exercise("act-2", T0.AddHours(2))], WriteOrigin.Live);

        _broadcast.Verify(
            b => b.BroadcastStorageCreateAsync(RealtimeCategories.Care, It.IsAny<object>()),
            Times.Once);
    }

    private Task DecomposeAsync(WriteOrigin origin)
    {
        var decomposer = DeviceStatusDecomposerDoubles.Build(
            aps: MicrosecondPrecision<IApsSnapshotRepository>.Wrap(new ApsSnapshotRepository(
                new TestNocturneDbContextFactory(_context), new SystemAuditContext(),
                NullLogger<ApsSnapshotRepository>.Instance)),
            stateSpans: new StateSpanService(
                MicrosecondPrecision<IStateSpanRepository>.Wrap(_spans), NullLogger<StateSpanService>.Instance));
        var status = new DeviceStatus
        {
            Id = "ds-1",
            Mills = new DateTimeOffset(T0).ToUnixTimeMilliseconds(),
            CreatedAt = T0.AddSeconds(13).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Device = "loop://iPhone",
            Loop = new LoopStatus(),
            Override = new OverrideStatus
            {
                Active = true,
                Name = "Exercise",
                Multiplier = 0.8,
                CurrentCorrectionRange = new CorrectionRange { MinValue = 100, MaxValue = 120 },
            },
        };
        return decomposer.DecomposeBatchAsync([status], null, origin);
    }

    [Fact]
    public async Task An_override_a_live_device_status_opens_is_sent_to_the_care_category()
    {
        await DecomposeAsync(WriteOrigin.Live);

        CreateWasSentOnce(RealtimeCategories.Care);
    }

    [Fact]
    public async Task An_override_a_backfilled_device_status_opens_is_sent_nowhere()
    {
        await DecomposeAsync(WriteOrigin.Backfill);

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.Override)).Should().ContainSingle();
        _broadcast.VerifyNoOtherCalls();
    }
}
