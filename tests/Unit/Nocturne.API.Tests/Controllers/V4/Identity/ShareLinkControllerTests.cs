using System.Threading;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// Verifies the share-link endpoints are gated on the <c>sharing.manage</c> permission. The GET
/// gate is security-load-bearing because the returned URL embeds the share token.
/// </summary>
public sealed class ShareLinkControllerTests
{
    private readonly Mock<IShareLinkService> _service = new();
    private readonly Mock<IAuthAuditService> _audit = new();

    public ShareLinkControllerTests() => LinkIs(new ShareLinkDto { Enabled = true });

    private ShareLinkController BuildController(params string[] grantedScopes) =>
        BuildController(historyClamped: false, grantedScopes);

    private ShareLinkController BuildController(bool historyClamped, params string[] grantedScopes) =>
        BuildController(historyClamped, accessEndsAt: null, grantedScopes);

    private static readonly DateTime CallerEnd = new(2026, 12, 1, 14, 0, 0, DateTimeKind.Utc);

    private ShareLinkController BuildController(DateTime accessEndsAt) =>
        BuildController(historyClamped: false, accessEndsAt, Scope.SharingManage, Scope.GlucoseRead);

    private ShareLinkController BuildController(bool historyClamped, DateTime? accessEndsAt, params string[] grantedScopes)
    {
        var tenantAccessor = SettableTenantAccessor.Resolved(Guid.NewGuid());

        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(grantedScopes);
        if (historyClamped)
            httpContext.RequestServices = TestRequestServices.HistoryClamped();

        if (accessEndsAt is { } end)
        {
            var subjectId = Guid.NewGuid();
            var tenantId = Guid.NewGuid();
            httpContext.Items["AuthContext"] = new AuthContext
            {
                IsAuthenticated = true,
                SubjectId = subjectId,
                TenantId = tenantId,
            };
            new RequestMembership(
                    subjectId,
                    tenantId,
                    new MembershipFacts(Guid.NewGuid(), new TenantMemberAccess(new HashSet<string>(grantedScopes), false, end), new TenantMemberAccess(new HashSet<string>(grantedScopes), false, end), null))
                .StoreOn(httpContext);
        }

        return new ShareLinkController(_service.Object, tenantAccessor, _audit.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Theory]
    [InlineData(nameof(ShareLinkController.GetShareLink))]
    [InlineData(nameof(ShareLinkController.RevealShareLink))]
    [InlineData(nameof(ShareLinkController.RotateShareLink))]
    [InlineData(nameof(ShareLinkController.DisableShareLink))]
    [InlineData(nameof(ShareLinkController.SetShareLinkFullHistory))]
    [InlineData(nameof(ShareLinkController.SetShareLinkScopes))]
    [InlineData(nameof(ShareLinkController.SetShareLinkScope))]
    public void Every_action_without_sharing_manage_is_forbidden_before_the_handler(string action)
    {
        ActionGate.Evaluate(
                typeof(ShareLinkController),
                action,
                new HashSet<string> { Scope.GlucoseRead },
                new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie })
            .ShouldBeScopeRefusal(Scope.SharingManage);
    }

    private static void ShouldRefuseTheHistoryCeiling(IActionResult? result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(
            "You can see the last 24 hours only, so you cannot give anyone more history than that.");
    }

    private void ShareHasFullHistory(bool fullHistory) =>
        LinkIs(new ShareLinkDto { Enabled = true, FullHistory = fullHistory });

    private void LinkIs(ShareLinkDto link) =>
        _service.Setup(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(link);

    private static void ShouldRefuseTheCategory(IActionResult? result, string category)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Title.Should().Be(GrantCeilingViolation.ExceedsGranter);
        details.Detail.Should().Contain($"'{category}'");
    }

    public enum Handing
    {
        MakeNewLink,
        Show,
        GiveFullHistory,
        KeepLast24Hours,
        TurnOff,
    }

    private static async Task<IActionResult?> RunAsync(ShareLinkController controller, Handing action) => (action switch
    {
        Handing.MakeNewLink => await controller.RotateShareLink(ct: CancellationToken.None),
        Handing.Show => await controller.RevealShareLink(CancellationToken.None),
        Handing.GiveFullHistory => await controller.SetShareLinkFullHistory(new SetShareFullHistoryRequest(true), CancellationToken.None),
        Handing.KeepLast24Hours => await controller.SetShareLinkFullHistory(new SetShareFullHistoryRequest(false), CancellationToken.None),
        _ => await controller.DisableShareLink(CancellationToken.None),
    }).Result;

    /// <summary>The caller reads glucose alone, and the link shares treatments too.</summary>
    [Theory]
    [InlineData(Handing.MakeNewLink, true)]
    [InlineData(Handing.Show, true)]
    [InlineData(Handing.GiveFullHistory, true)]
    [InlineData(Handing.KeepLast24Hours, false)]
    [InlineData(Handing.TurnOff, false)]
    public async Task A_caller_can_only_hand_out_a_link_to_the_categories_they_can_read(Handing action, bool refused)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = true, Scopes = [Scope.GlucoseRead, Scope.TreatmentsRead] });

        var result = await RunAsync(BuildController(Scope.SharingManage, Scope.GlucoseRead), action);

        if (refused)
            ShouldRefuseTheCategory(result, Scope.TreatmentsRead);
        else
            result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [InlineData(Handing.MakeNewLink)]
    [InlineData(Handing.Show)]
    [InlineData(Handing.GiveFullHistory)]
    public async Task A_caller_who_reads_every_category_of_the_link_may_hand_it_out(Handing action)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = true, Scopes = [Scope.GlucoseRead, Scope.TreatmentsRead] });

        (await RunAsync(BuildController(Scope.SharingManage, Scope.GlucoseRead, Scope.TreatmentsReadWrite), action))
            .Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [InlineData(Scope.TreatmentsRead, true)]
    [InlineData(Scope.GlucoseRead, false)]
    public async Task Turning_a_link_on_is_judged_on_the_categories_a_new_link_shares(string held, bool refused)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = false });

        var result = (await BuildController(Scope.SharingManage, held).RotateShareLink(ct: CancellationToken.None)).Result;

        if (refused)
            ShouldRefuseTheCategory(result, Scope.GlucoseRead);
        else
            result.Should().BeOfType<OkObjectResult>();
    }

    internal static void ShouldSayTheLinkIsOff(IActionResult? result) => ShouldSay(result, ShareLinkProblemCodes.LinkOff);

    internal static void ShouldSayTheLinkIsOn(IActionResult? result) => ShouldSay(result, ShareLinkProblemCodes.LinkOn);

    internal static void ShouldSayTheLinkWasReplaced(IActionResult? result) =>
        ShouldSay(result, ShareLinkProblemCodes.LinkReplaced);

    private static void ShouldSay(IActionResult? result, string code)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(code);
    }

    /// <summary>Null changes the categories.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task What_a_link_shares_cannot_be_changed_while_it_is_off(bool? fullHistory)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = false });
        var controller = BuildController(Scope.SharingManage, Scope.GlucoseRead);

        var result = fullHistory is { } full
            ? await controller.SetShareLinkFullHistory(new SetShareFullHistoryRequest(full), CancellationToken.None)
            : await controller.SetShareLinkScopes(new SetShareScopesRequest([Scope.GlucoseRead]), CancellationToken.None);

        ShouldSayTheLinkIsOff(result.Result);
        _service.Verify(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        _service.VerifyNoOtherCalls();
        _audit.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_who_replaces_a_link_does_not_turn_one_on(bool linkOn)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = linkOn });

        var result = (await BuildController(Scope.SharingManage, Scope.GlucoseRead).RotateShareLink(replace: true, ct: CancellationToken.None)).Result;

        if (linkOn)
        {
            result.Should().BeOfType<OkObjectResult>();
            return;
        }

        ShouldSayTheLinkIsOff(result);
        _service.Verify(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        _service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task A_caller_who_names_a_link_does_not_turn_one_on(bool? replace)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = false });

        var result = (await BuildController(Scope.SharingManage, Scope.GlucoseRead)
            .RotateShareLink(replace, LinkMade, CancellationToken.None)).Result;

        ShouldSayTheLinkIsOff(result);
        _service.Verify(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        _service.VerifyNoOtherCalls();
    }

    private static readonly DateTime LinkMade = new DateTime(2026, 11, 20, 9, 30, 15, 123, DateTimeKind.Utc).AddTicks(4560);

    /// <summary>A browser holds a time to the millisecond, and the server stores it to the microsecond.</summary>
    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(null, 0, false)]
    [InlineData(true, -4560, false)]
    [InlineData(true, TimeSpan.TicksPerMillisecond, true)]
    [InlineData(true, -TimeSpan.TicksPerHour, true)]
    [InlineData(null, -TimeSpan.TicksPerHour, true)]
    public async Task A_caller_who_names_a_link_replaces_that_link_only(bool? replace, long ticksOff, bool refused)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = true, LinkCreatedAt = LinkMade });

        var result = (await BuildController(Scope.SharingManage, Scope.GlucoseRead)
            .RotateShareLink(replace, LinkMade.AddTicks(ticksOff), CancellationToken.None)).Result;

        if (!refused)
        {
            result.Should().BeOfType<OkObjectResult>();
            return;
        }

        ShouldSayTheLinkWasReplaced(result);
        _service.Verify(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        _service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_who_turns_a_link_on_does_not_replace_one(bool linkOn)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = linkOn });

        var result = (await BuildController(Scope.SharingManage, Scope.GlucoseRead).RotateShareLink(replace: false, ct: CancellationToken.None)).Result;

        if (!linkOn)
        {
            result.Should().BeOfType<OkObjectResult>();
            return;
        }

        ShouldSayTheLinkIsOn(result);
        _service.Verify(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        _service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_who_does_not_say_which_they_mean_gets_a_new_link_either_way(bool linkOn)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = linkOn });

        var result = await BuildController(Scope.SharingManage, Scope.GlucoseRead).RotateShareLink(ct: CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_link_that_gained_a_category_before_it_was_revealed_is_not_handed_over()
    {
        LinkIs(new ShareLinkDto { Enabled = true, Scopes = [Scope.GlucoseRead] });
        _service.Setup(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(
            new ShareLinkDto { Enabled = true, Url = "https://abc.share.example.test", Scopes = [Scope.GlucoseRead, Scope.TreatmentsRead] });

        var result = await BuildController(Scope.SharingManage, Scope.GlucoseRead).RevealShareLink(CancellationToken.None);

        ShouldRefuseTheCategory(result.Result, Scope.TreatmentsRead);
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetShareLink_names_the_categories_the_caller_cannot_share()
    {
        async Task<ShareLinkDto> ReadAsync(params string[] held) =>
            (await BuildController([Scope.SharingManage, .. held]).GetShareLink(CancellationToken.None)).Result
                .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ShareLinkDto>().Subject;

        (await ReadAsync(Scope.GlucoseRead, Scope.TreatmentsReadWrite)).CallerMayNotShareScopes.Should()
            .BeEquivalentTo(Scope.PublicShareScopes.Except([Scope.GlucoseRead, Scope.TreatmentsRead]));
        (await ReadAsync([.. Scope.PublicShareScopes])).CallerMayNotShareScopes.Should().BeEmpty();
    }

    [Fact]
    public async Task SetShareLinkFullHistory_byAClampedCaller_isRefused()
    {
        var controller = BuildController(historyClamped: true, Scope.SharingManage);

        var result = await controller.SetShareLinkFullHistory(
            new SetShareFullHistoryRequest(true), CancellationToken.None);

        ShouldRefuseTheHistoryCeiling(result.Result);
        _service.Verify(s => s.SetFullHistoryAsync(
            It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetShareLinkFullHistory_byAClampedCaller_mayStillNarrowTheShare()
    {
        _service.Setup(s => s.SetFullHistoryAsync(It.IsAny<Guid>(), false, It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = true, FullHistory = false });
        var controller = BuildController(historyClamped: true, Scope.SharingManage);

        var result = await controller.SetShareLinkFullHistory(
            new SetShareFullHistoryRequest(false), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task RevealAndRotate_ofAFullHistoryShare_byAClampedCaller_areRefused()
    {
        ShareHasFullHistory(true);
        var controller = BuildController(historyClamped: true, Scope.SharingManage);

        ShouldRefuseTheHistoryCeiling((await controller.RevealShareLink(CancellationToken.None)).Result);
        ShouldRefuseTheHistoryCeiling((await controller.RotateShareLink(ct: CancellationToken.None)).Result);
        _service.Verify(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _service.Verify(s => s.RotateAsync(It.IsAny<Guid>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, "add", true)]
    [InlineData(true, "swap", true)]
    [InlineData(true, "remove", false)]
    [InlineData(true, "keep", false)]
    [InlineData(false, "add", false)]
    public async Task SetShareLinkScopes_byAClampedCaller_isRefusedOnlyWhenItAddsToAFullHistoryShare(
        bool fullHistory, string change, bool refused)
    {
        ServiceAnswersEveryWrite();
        _service.Setup(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = true, FullHistory = fullHistory, Scopes = [Scope.GlucoseRead, Scope.DevicesRead] });
        var controller = BuildController(
            historyClamped: true, Scope.SharingManage, Scope.GlucoseRead, Scope.DevicesRead, Scope.TreatmentsRead);
        List<string> scopes = change switch
        {
            "add" => [Scope.GlucoseRead, Scope.DevicesRead, Scope.TreatmentsRead],
            "swap" => [Scope.GlucoseRead, Scope.TreatmentsRead],
            "remove" => [Scope.GlucoseRead],
            _ => [Scope.DevicesRead, Scope.GlucoseRead],
        };

        var result = await controller.SetShareLinkScopes(new SetShareScopesRequest(scopes), CancellationToken.None);

        if (refused)
            ShouldRefuseTheHistoryCeiling(result.Result);
        else
            result.Result.Should().BeOfType<OkObjectResult>();
        _service.Verify(
            s => s.SetScopesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()),
            refused ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task GetShareLink_saysWhetherTheCallerMayAddACategory(bool clamped, bool fullHistory, bool mayNotAdd)
    {
        ShareHasFullHistory(fullHistory);

        var result = await BuildController(historyClamped: clamped, Scope.SharingManage).GetShareLink(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ShareLinkDto>()
            .Which.CallerMayNotAddScopes.Should().Be(mayNotAdd);
    }

    [Fact]
    public async Task Reveal_ofA24HourShare_byAClampedCaller_isAllowed()
    {
        ShareHasFullHistory(false);
        _service.Setup(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = true, Url = null });
        var controller = BuildController(historyClamped: true, Scope.SharingManage);

        var result = await controller.RevealShareLink(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task RevealShareLink_records_who_was_handed_the_link()
    {
        _service.Setup(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = true, Url = "https://abc.share.nocturne.run" });
        var controller = BuildController(Scope.SharingManage);

        await controller.RevealShareLink(CancellationToken.None);

        // detailsJson is pinned to null, not It.IsAny: writing the URL into the audit row is
        // exactly the leak this endpoint exists to avoid, and an any-matcher cannot see it.
        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.ShareLinkRevealed, It.IsAny<Guid?>(), true,
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.Is<string?>(detailsJson => detailsJson == null),
            It.IsAny<Guid?>(), It.IsAny<AuthAuditActor>(), It.IsAny<Guid?>()), Times.Once);
    }

    [Fact]
    public async Task RevealShareLink_records_nothing_when_there_was_no_link_to_hand_over()
    {
        _service.Setup(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = true, Url = null, CanReveal = false });
        var controller = BuildController(Scope.SharingManage);

        await controller.RevealShareLink(CancellationToken.None);

        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetShareLink_with_sharing_manage_returns_the_link_state()
    {
        _service.Setup(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = false });
        var controller = BuildController(Scope.SharingManage);

        var result = await controller.GetShareLink(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        _service.Verify(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetShareLinkScopes_with_sharing_manage_applies_the_scopes()
    {
        _service.Setup(s => s.SetScopesAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = true, Scopes = [Scope.GlucoseRead] });
        var controller = BuildController(Scope.SharingManage, Scope.GlucoseRead);

        var result = await controller.SetShareLinkScopes(
            new SetShareScopesRequest([Scope.GlucoseRead]), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        _service.Verify(s => s.SetScopesAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetShareLinkScopes_beyond_what_the_caller_can_read_is_refused()
    {
        var controller = BuildController(Scope.SharingManage, Scope.GlucoseRead);

        var result = await controller.SetShareLinkScopes(
            new SetShareScopesRequest([Scope.GlucoseRead, Scope.TreatmentsRead]), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _service.Verify(s => s.SetScopesAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetShareLinkScopes_returns_bad_request_for_invalid_scopes()
    {
        _service.Setup(s => s.SetScopesAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("Invalid public share scopes: bogus.read"));
        var controller = BuildController(Scope.SharingManage);

        var result = await controller.SetShareLinkScopes(
            new SetShareScopesRequest(["bogus.read"]), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task One_category_cannot_be_switched_while_the_link_is_off()
    {
        LinkIs(new ShareLinkDto { Enabled = false });
        var controller = BuildController(Scope.SharingManage, Scope.GlucoseRead);

        var result = await controller.SetShareLinkScope(Scope.GlucoseRead, new SetShareScopeRequest(true), CancellationToken.None);

        ShouldSayTheLinkIsOff(result.Result);
        VerifySwitched(Times.Never());
    }

    /// <summary>The caller reads glucose and devices. Refused with the category that they cannot read, or not.</summary>
    [Theory]
    [InlineData(new[] { Scope.GlucoseRead }, Scope.TreatmentsRead, true, Scope.TreatmentsRead)]
    [InlineData(new[] { Scope.GlucoseRead }, Scope.DevicesRead, true, null)]
    [InlineData(new[] { Scope.GlucoseRead, Scope.TreatmentsRead }, Scope.DevicesRead, true, Scope.TreatmentsRead)]
    [InlineData(new[] { Scope.GlucoseRead, Scope.TreatmentsRead }, Scope.GlucoseRead, false, Scope.TreatmentsRead)]
    [InlineData(new[] { Scope.GlucoseRead, Scope.TreatmentsRead }, Scope.TreatmentsRead, false, null)]
    public async Task A_switch_is_judged_on_what_the_link_then_shares(string[] stored, string scope, bool shared, string? refusedFor)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = true, Scopes = [.. stored] });
        var controller = BuildController(Scope.SharingManage, Scope.GlucoseRead, Scope.DevicesRead);

        var result = await controller.SetShareLinkScope(scope, new SetShareScopeRequest(shared), CancellationToken.None);

        if (refusedFor is not null)
            ShouldRefuseTheCategory(result.Result, refusedFor);
        else
            result.Result.Should().BeOfType<OkObjectResult>();
        VerifySwitched(refusedFor is null ? Times.Once() : Times.Never(), scope, shared);
    }

    [Theory]
    [InlineData(true, Scope.DevicesRead, true, true)]
    [InlineData(true, Scope.GlucoseRead, true, false)]
    [InlineData(true, Scope.GlucoseRead, false, false)]
    [InlineData(false, Scope.DevicesRead, true, false)]
    public async Task A_clamped_caller_may_not_switch_a_category_on_for_a_full_history_share(
        bool fullHistory, string scope, bool shared, bool refused)
    {
        ServiceAnswersEveryWrite();
        LinkIs(new ShareLinkDto { Enabled = true, FullHistory = fullHistory, Scopes = [Scope.GlucoseRead] });
        var controller = BuildController(historyClamped: true, Scope.SharingManage, Scope.GlucoseRead, Scope.DevicesRead);

        var result = await controller.SetShareLinkScope(scope, new SetShareScopeRequest(shared), CancellationToken.None);

        if (refused)
            ShouldRefuseTheHistoryCeiling(result.Result);
        else
            result.Result.Should().BeOfType<OkObjectResult>();
        VerifySwitched(refused ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "Shared": null }""")]
    public void A_switch_that_does_not_say_which_way_is_not_read(string body)
    {
        var read = () => System.Text.Json.JsonSerializer.Deserialize<SetShareScopeRequest>(body);

        read.Should().Throw<System.Text.Json.JsonException>();
    }

    private void VerifySwitched(Times times, string? scope = null, bool? shared = null) =>
        _service.Verify(s => s.SwitchScopeAsync(
            It.IsAny<Guid>(), It.Is<string>(v => scope == null || v == scope), It.Is<bool>(v => shared == null || v == shared),
            It.IsNotNull<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), times);

    private static void ShouldRefuseTheEndDate(IActionResult? result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(
            "Your access ends on a date, so you cannot change public sharing.");
    }

    private void ServiceAnswersEveryWrite()
    {
        var link = new ShareLinkDto { Enabled = true };
        _service.Setup(s => s.RotateAsync(It.IsAny<Guid>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>())).ReturnsAsync(link);
        _service.Setup(s => s.DisableAsync(It.IsAny<Guid>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>())).ReturnsAsync(link);
        _service.Setup(s => s.SetFullHistoryAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>())).ReturnsAsync(link);
        _service.Setup(s => s.SetScopesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>())).ReturnsAsync(link);
        _service.Setup(s => s.SwitchScopeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>())).ReturnsAsync(link);
        _service.Setup(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(link);
    }

    public static TheoryData<string> ChangingActions => new()
    {
        nameof(ShareLinkController.RotateShareLink),
        nameof(ShareLinkController.DisableShareLink),
        nameof(ShareLinkController.SetShareLinkFullHistory),
        nameof(ShareLinkController.SetShareLinkScopes),
        nameof(ShareLinkController.SetShareLinkScope),
    };

    private static async Task<IActionResult?> ChangeAsync(ShareLinkController controller, string action) => action switch
    {
        nameof(ShareLinkController.RotateShareLink) => (await controller.RotateShareLink(ct: CancellationToken.None)).Result,
        nameof(ShareLinkController.DisableShareLink) => (await controller.DisableShareLink(CancellationToken.None)).Result,
        nameof(ShareLinkController.SetShareLinkFullHistory) =>
            (await controller.SetShareLinkFullHistory(new SetShareFullHistoryRequest(false), CancellationToken.None)).Result,
        nameof(ShareLinkController.SetShareLinkScope) =>
            (await controller.SetShareLinkScope(Scope.GlucoseRead, new SetShareScopeRequest(true), CancellationToken.None)).Result,
        _ => (await controller.SetShareLinkScopes(new SetShareScopesRequest([Scope.GlucoseRead]), CancellationToken.None)).Result,
    };

    [Theory]
    [MemberData(nameof(ChangingActions))]
    public async Task Every_change_by_a_caller_whose_access_ends_is_refused_and_calls_no_service_method(string action)
    {
        ServiceAnswersEveryWrite();
        var controller = BuildController(CallerEnd);

        ShouldRefuseTheEndDate(await ChangeAsync(controller, action));

        _service.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(ChangingActions))]
    public async Task Every_change_by_a_caller_with_no_end_is_allowed(string action)
    {
        ServiceAnswersEveryWrite();
        var controller = BuildController(Scope.SharingManage, Scope.GlucoseRead);

        (await ChangeAsync(controller, action)).Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Reading_and_revealing_still_answer_a_caller_whose_access_ends()
    {
        ShareHasFullHistory(false);
        _service.Setup(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareLinkDto { Enabled = true, Url = "https://abc.share.nocturne.run" });
        var controller = BuildController(CallerEnd);

        (await controller.GetShareLink(CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.RevealShareLink(CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
    }

    private ShareLinkController BuildMixedController(GrantCeiling? ceiling)
    {
        var controller = BuildController(Scope.SharingManage, Scope.GlucoseRead, Scope.TreatmentsRead);
        controller.HttpContext.SetGrantCeiling(ceiling);
        return controller;
    }

    [Fact]
    public async Task A_mixed_member_may_not_publish_a_category_only_the_team_gives()
    {
        var controller = BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.SharingManage, Scope.GlucoseRead }, null, false));

        var result = await controller.SetShareLinkScopes(
            new SetShareScopesRequest([Scope.GlucoseRead, Scope.TreatmentsRead]), CancellationToken.None);

        ShouldRefuseTheCategory(result.Result, Scope.TreatmentsRead);
        _service.Verify(s => s.SetScopesAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_mixed_member_may_publish_what_the_direct_reason_reads()
    {
        ServiceAnswersEveryWrite();
        var controller = BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.SharingManage, Scope.GlucoseRead }, null, false));

        (await controller.SetShareLinkScopes(new SetShareScopesRequest([Scope.GlucoseRead]), CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_mixed_member_whose_direct_reason_is_clamped_may_not_widen_the_share_or_hand_out_a_full_history_link()
    {
        ShareHasFullHistory(true);
        var controller = BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.SharingManage, Scope.GlucoseRead }, null, true));

        ShouldRefuseTheHistoryCeiling((await controller.SetShareLinkFullHistory(new SetShareFullHistoryRequest(true), CancellationToken.None)).Result);
        ShouldRefuseTheHistoryCeiling((await controller.RevealShareLink(CancellationToken.None)).Result);
        ShouldRefuseTheHistoryCeiling((await controller.RotateShareLink(ct: CancellationToken.None)).Result);
        _service.Verify(s => s.SetFullHistoryAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Never);
        _service.Verify(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _service.Verify(s => s.RotateAsync(It.IsAny<Guid>(), It.IsAny<Func<ShareLinkDto, bool>?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(ChangingActions))]
    public async Task Every_change_by_a_mixed_member_whose_direct_reason_ends_is_refused(string action)
    {
        ServiceAnswersEveryWrite();
        var controller = BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.SharingManage, Scope.GlucoseRead }, CallerEnd, false));

        ShouldRefuseTheEndDate(await ChangeAsync(controller, action));
        _service.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(ChangingActions))]
    public async Task Every_change_by_a_team_only_member_is_refused(string action)
    {
        ServiceAnswersEveryWrite();
        var controller = BuildMixedController(null);

        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam((await ChangeAsync(controller, action))!);
        _service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_team_only_member_is_not_handed_the_link()
    {
        ShareHasFullHistory(false);
        var controller = BuildMixedController(null);

        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam((await controller.RevealShareLink(CancellationToken.None)).Result!);
        _service.Verify(s => s.RevealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetShareLink_carries_the_callers_own_end()
    {
        ShareHasFullHistory(false);
        var dated = (await BuildController(CallerEnd).GetShareLink(CancellationToken.None)).Result
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ShareLinkDto>().Subject.CallerAccessEndsAt;

        ShareHasFullHistory(false);
        var open = (await BuildController(Scope.SharingManage).GetShareLink(CancellationToken.None)).Result
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ShareLinkDto>().Subject.CallerAccessEndsAt;

        dated.Should().Be(CallerEnd);
        open.Should().BeNull();
    }
}
