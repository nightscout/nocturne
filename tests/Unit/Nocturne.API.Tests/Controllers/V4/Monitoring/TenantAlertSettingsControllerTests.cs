using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// <see cref="TenantAlertSettingsController"/> after ADR 0004 D5: the manual-DND toggle is
/// backed by a <c>scope=all</c> <c>dnd_windows</c> row (request/response shape unchanged).
/// Scheduled fields still persist on the settings row.
/// </summary>
[Trait("Category", "Unit")]
public class TenantAlertSettingsControllerTests
{
    private static readonly Guid Tenant = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    [Fact]
    public async Task ToggleOn_createsAnActiveAllWindow_andResponseReflectsIt()
    {
        var (controller, options) = NewController();

        var resp = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = true }, CancellationToken.None));

        resp.DndManualActive.Should().BeTrue();
        resp.DndManualStartedAt.Should().NotBeNull();

        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        var windows = await db.DndWindows.Where(w => w.Scope == DndScope.All && w.ClearedAt == null).ToListAsync();
        windows.Should().ContainSingle().Which.Source.Should().Be("web");
    }

    [Fact]
    public async Task ToggleOff_clearsTheActiveAllWindow()
    {
        var (controller, options) = NewController();
        await controller.Update(new UpdateTenantAlertSettingsRequest { DndManualActive = true }, CancellationToken.None);

        var resp = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = false }, CancellationToken.None));

        resp.DndManualActive.Should().BeFalse();

        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        (await db.DndWindows.CountAsync(w => w.Scope == DndScope.All && w.ClearedAt == null)).Should().Be(0);
        // The row is retained (audit), just cleared.
        (await db.DndWindows.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ToggleOff_clearsAFutureStartedAllWindow()
    {
        var (controller, options) = NewController();

        // A pending mute: uncleared scope=all window that has not started yet.
        var futureId = Guid.CreateVersion7();
        await using (var seed = new NocturneDbContext(options) { TenantId = Tenant })
        {
            seed.DndWindows.Add(new DndWindowEntity
            {
                Id = futureId,
                TenantId = Tenant,
                Scope = DndScope.All,
                StartedAt = DateTime.UtcNow.AddHours(1),
                EndsAt = DateTime.UtcNow.AddHours(2),
                Source = "web",
            });
            await seed.SaveChangesAsync();
        }

        var resp = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = false }, CancellationToken.None));
        resp.DndManualActive.Should().BeFalse();

        // An explicit "DND off" cancels the pending mute; it must not activate later.
        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        var window = await db.DndWindows.SingleAsync(w => w.Id == futureId);
        window.ClearedAt.Should().NotBeNull();
        window.ClearedBy.Should().BeNull("toggle-off is a user-clear, not a supersede");
    }

    [Fact]
    public async Task ToggleOn_whenAlreadyOn_keepsOneWindow_andPreservesTheStartedAnchor()
    {
        var (controller, options) = NewController();
        var first = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = true }, CancellationToken.None));

        var second = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = true, DndManualUntil = DateTime.UtcNow.AddHours(2) },
            CancellationToken.None));

        // Still exactly one active all-window; the for_minutes anchor (StartedAt) is unchanged.
        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        (await db.DndWindows.CountAsync(w => w.Scope == DndScope.All && w.ClearedAt == null)).Should().Be(1);
        second.DndManualStartedAt.Should().Be(first.DndManualStartedAt);
        second.DndManualUntil.Should().NotBeNull();
    }

    [Fact]
    public async Task ToggleOn_withPastUntil_isRejected_andWritesNothing()
    {
        var (controller, options) = NewController();

        var result = await controller.Update(
            new UpdateTenantAlertSettingsRequest
            {
                DndManualActive = true,
                DndManualUntil = DateTime.UtcNow.AddMinutes(-5),
            },
            CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);

        // No never-active window row, no settings upsert.
        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        (await db.DndWindows.CountAsync()).Should().Be(0);
        (await db.TenantAlertSettings.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Get_reflectsTheActiveWindow_andSchedulePersistsOnTheRow()
    {
        var (controller, _) = NewController();
        await controller.Update(
            new UpdateTenantAlertSettingsRequest
            {
                DndManualActive = true,
                DndScheduleEnabled = true,
                DndScheduleStart = new TimeOnly(22, 0),
                DndScheduleEnd = new TimeOnly(7, 0),
            },
            CancellationToken.None);

        var got = OkValue(await controller.Get(CancellationToken.None));

        got.DndManualActive.Should().BeTrue();
        got.DndScheduleEnabled.Should().BeTrue();
        got.DndScheduleStart.Should().Be(new TimeOnly(22, 0));
        got.DndScheduleEnd.Should().Be(new TimeOnly(7, 0));
    }

    [Fact]
    public async Task AnOmittedManualToggle_leavesTheMuteAlone()
    {
        var (controller, options) = NewController();
        var muted = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = true }, CancellationToken.None));

        // A save that only touches the schedule — dndManualActive absent. dnd_windows is shared
        // with DndWindowsController (devices post to it directly), so an absent toggle must not
        // be read as "off" and cancel a mute this request said nothing about.
        var resp = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest
            {
                DndManualActive = null,
                DndScheduleEnabled = true,
                DndScheduleStart = new TimeOnly(22, 0),
                DndScheduleEnd = new TimeOnly(7, 0),
            },
            CancellationToken.None));

        resp.DndManualActive.Should().BeTrue();
        resp.DndManualStartedAt.Should().Be(muted.DndManualStartedAt);
        resp.DndScheduleEnabled.Should().BeTrue();

        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        (await db.DndWindows.CountAsync(w => w.Scope == DndScope.All && w.ClearedAt == null)).Should().Be(1);
    }

    [Fact]
    public async Task AnOmittedManualToggle_doesNotRewriteTheMutesExpiry()
    {
        var (controller, options) = NewController();
        var until = DateTime.UtcNow.AddMinutes(30);
        await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = true, DndManualUntil = until },
            CancellationToken.None);

        // Without the manual toggle, a timed mute must keep its expiry rather than being
        // silently promoted to indefinite by a schedule-only save.
        await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = null, DndScheduleEnabled = true },
            CancellationToken.None);

        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        var window = await db.DndWindows.SingleAsync(w => w.Scope == DndScope.All && w.ClearedAt == null);
        window.EndsAt.Should().BeCloseTo(until, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("2026-03-10T02:00:00Z", false)]
    [InlineData("2026-03-10T12:00:00Z", true)]
    [InlineData("2026-03-10T20:00:00Z", false)]
    [InlineData("2026-03-10T17:00:00Z", true)]
    public async Task ScheduleActiveNow_followsTheWindowInThePatientsZone(string utcNow, bool expected)
    {
        var (controller, _) = NewController(DateTimeOffset.Parse(utcNow), "Australia/Sydney");
        await controller.Update(OvernightSchedule(), CancellationToken.None);

        var got = OkValue(await controller.Get(CancellationToken.None));

        got.DndScheduleActiveNow.Should().Be(expected);
        got.DndManualActive.Should().BeFalse();
    }

    [Theory]
    [InlineData("2026-03-10T12:00:00Z", false)]
    [InlineData("2026-03-10T23:00:00Z", true)]
    [InlineData("2026-03-11T02:00:00Z", true)]
    [InlineData("2026-03-11T07:00:00Z", false)]
    public async Task ScheduleActiveNow_acrossMidnight_inUtc(string utcNow, bool expected)
    {
        var (controller, _) = NewController(DateTimeOffset.Parse(utcNow), "UTC");
        await controller.Update(OvernightSchedule(), CancellationToken.None);

        OkValue(await controller.Get(CancellationToken.None)).DndScheduleActiveNow.Should().Be(expected);
    }

    [Fact]
    public async Task ScheduleActiveNow_isFalseWhenTheScheduleIsDisabled()
    {
        var (controller, _) = NewController(DateTimeOffset.Parse("2026-03-10T23:30:00Z"), "UTC");
        var request = OvernightSchedule();
        request.DndScheduleEnabled = false;

        var resp = OkValue(await controller.Update(request, CancellationToken.None));

        resp.DndScheduleActiveNow.Should().BeFalse();
    }

    [Fact]
    public async Task Update_whenTheTimezoneCannotBeResolved_writesNothing()
    {
        var (controller, options) = NewController(timezoneFailure: new InvalidOperationException("no profile"));

        var act = () => controller.Update(OvernightSchedule(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        (await db.TenantAlertSettings.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ToggleOn_whenTheClockAdvancesDuringTheWrite_answersTheNewMuteAsOn()
    {
        var (controller, _) = NewController(autoAdvance: TimeSpan.FromMilliseconds(1));

        var resp = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = true }, CancellationToken.None));

        resp.DndManualActive.Should().BeTrue();
        resp.DndManualStartedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task WithNoSchedule_aFailedZoneReadStopsNeitherTheGetNorTheManualToggle()
    {
        var (controller, options) = NewController(timezoneFailure: new InvalidOperationException("no profile"));

        OkValue(await controller.Get(CancellationToken.None)).DndManualActive.Should().BeFalse();
        var resp = OkValue(await controller.Update(
            new UpdateTenantAlertSettingsRequest { DndManualActive = true }, CancellationToken.None));

        resp.DndManualActive.Should().BeTrue();
        await using var db = new NocturneDbContext(options) { TenantId = Tenant };
        (await db.DndWindows.CountAsync(w => w.Scope == DndScope.All && w.ClearedAt == null)).Should().Be(1);
    }

    [Fact]
    public async Task ManualMute_doesNotMakeTheScheduleActive()
    {
        var (controller, _) = NewController(DateTimeOffset.Parse("2026-03-10T12:00:00Z"), "UTC");
        var request = OvernightSchedule();
        request.DndManualActive = true;

        var resp = OkValue(await controller.Update(request, CancellationToken.None));

        resp.DndManualActive.Should().BeTrue();
        resp.DndScheduleActiveNow.Should().BeFalse();
    }

    // ---- helpers ----

    private static UpdateTenantAlertSettingsRequest OvernightSchedule() => new()
    {
        DndScheduleEnabled = true,
        DndScheduleStart = new TimeOnly(22, 0),
        DndScheduleEnd = new TimeOnly(7, 0),
    };

    private static (TenantAlertSettingsController Controller, DbContextOptions<NocturneDbContext> Options) NewController(
        DateTimeOffset? now = null, string? timezoneId = null, Exception? timezoneFailure = null,
        TimeSpan? autoAdvance = null)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var seed = new NocturneDbContext(options) { TenantId = Tenant };
        var factory = new TestNocturneDbContextFactory(seed);
        var therapy = new Mock<ITherapySettingsResolver>();
        var timezone = therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()));
        if (timezoneFailure is null) timezone.ReturnsAsync(timezoneId);
        else timezone.ThrowsAsync(timezoneFailure);
        var time = new FakeTimeProvider(now ?? DateTimeOffset.UtcNow) { AutoAdvanceAmount = autoAdvance ?? TimeSpan.Zero };
        var controller = new TenantAlertSettingsController(
            new TenantAlertSettingsRepository(factory, time),
            DoNotDisturbNows.Over(
                new TenantAlertSettingsRepository(factory, time),
                new DndWindowRepository(factory, time),
                therapy.Object),
            Mock.Of<IRelayFallbackChannels>(),
            Mock.Of<ITenantMembershipRepository>(),
            Mock.Of<ITenantAccessor>(),
            time);
        return (controller, options);
    }

    [Theory]
    [InlineData(Scope.AlertsRead, false)]
    [InlineData(Scope.AlertsReadWrite, true)]
    public async Task Only_a_caller_who_may_change_the_fallback_channels_gets_where_they_go(string scope, bool sent)
    {
        RelayFallbackChannel[] stored = [.. RelayFallbackChannel.Allowed.Select(t => new RelayFallbackChannel(t, $"address-of-{t}", Secret: t == ChannelType.Webhook ? "ciphertext" : null))];
        var fallback = new Mock<IRelayFallbackChannels>();
        fallback.Setup(f => f.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var http = new DefaultHttpContext();
        http.Items[AuthContextKeys.GrantedScopes] = new HashSet<string> { scope };
        var controller = new TenantAlertSettingsController(
            Mock.Of<ITenantAlertSettingsRepository>(), Mock.Of<IDoNotDisturbNow>(), fallback.Object,
            Mock.Of<ITenantMembershipRepository>(), Mock.Of<ITenantAccessor>(), TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var result = await controller.GetRelayFallback(CancellationToken.None);

        var body = JsonSerializer.SerializeToNode(
            result.Result.Should().BeOfType<OkObjectResult>().Subject.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var channels = body["channels"]!.AsArray().Select(c => c!.AsObject()).ToList();
        channels.Select(c => c["channelType"]!.GetValue<string>())
            .Should().Equal(stored.Select(c => EnumWireNames<ChannelType>.Of(c.ChannelType)));
        body.ToJsonString().Should().NotContain("ciphertext");
        channels.Where(c => c["hasSecret"]!.GetValue<bool>()).Select(c => c["channelType"]!.GetValue<string>())
            .Should().Equal(sent ? ["webhook"] : []);
        if (sent)
            channels.Select(c => c["destination"]!.GetValue<string>()).Should().Equal(stored.Select(c => c.Destination));
        else
        {
            channels.Should().OnlyContain(c => !c.ContainsKey("destination"));
            body.ToJsonString().Should().NotContain("address-of-");
        }
    }

    [Fact]
    public async Task A_save_hands_on_each_secret_as_absent_blank_or_typed()
    {
        var fallback = new Mock<IRelayFallbackChannels>();
        fallback.Setup(f => f.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var controller = new TenantAlertSettingsController(
            Mock.Of<ITenantAlertSettingsRepository>(), Mock.Of<IDoNotDisturbNow>(), fallback.Object,
            Mock.Of<ITenantMembershipRepository>(), Mock.Of<ITenantAccessor>(), TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        string?[] secrets = [null, "", "typed"];

        await controller.UpdateRelayFallback(new UpdateRelayFallbackChannelsRequest
        {
            Channels =
            [
                .. secrets.Select((s, i) => new RelayFallbackChannelDto
                {
                    ChannelType = ChannelType.Webhook, Destination = $"https://example.test/{i}", Secret = s,
                }),
            ],
        }, CancellationToken.None);

        fallback.Verify(f => f.SaveAsync(
            It.Is<IReadOnlyList<RelayFallbackChannel>>(c => c.Select(x => x.Secret).SequenceEqual(secrets)),
            It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static TenantAlertSettingsResponse OkValue(ActionResult<TenantAlertSettingsResponse> result)
    {
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<TenantAlertSettingsResponse>().Subject;
    }
}
