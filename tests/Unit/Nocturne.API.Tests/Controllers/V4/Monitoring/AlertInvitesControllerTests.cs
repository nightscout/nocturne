using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

[Trait("Category", "Unit")]
public class AlertInvitesControllerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Caller = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Channel = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly Mock<IAlertInviteRepository> _invites = new(MockBehavior.Strict);
    private readonly Mock<IAlertRuleRepository> _rules = new();

    private AlertInvitesController Controller(Guid? subject = null)
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = subject is not null, SubjectId = subject };
        return new AlertInvitesController(_invites.Object, _rules.Object, new FakeTimeProvider(Now))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static AlertInviteRecord Record(bool used = false, DateTime? expires = null, string scope = "view_acknowledge") =>
        new(Guid.NewGuid(), "tok", Channel, scope, used, expires ?? Now.UtcDateTime.AddDays(1), Now.UtcDateTime);

    [Fact]
    public async Task CreateInvite_withNoScopeStoresViewAcknowledgeMadeByTheCallerAtTheClock()
    {
        _rules.Setup(r => r.ChannelExistsAsync(Channel, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _invites.Setup(i => i.CreateAsync(
                It.Is<NewAlertInvite>(n => n.CreatedBy == Caller && n.AlertRuleChannelId == Channel
                    && n.PermissionScope == "view_acknowledge" && n.Now == Now.UtcDateTime),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Record());

        var result = await Controller(Caller).CreateInvite(
            new CreateAlertInviteRequest { AlertRuleChannelId = Channel }, CancellationToken.None);

        result.Result.Should().BeOfType<CreatedAtActionResult>().Which.Value
            .Should().BeOfType<AlertInviteResponse>().Which.PermissionScope.Should().Be("view_acknowledge");
    }

    [Fact]
    public async Task CreateInvite_keepsTheScopeTheCallerAsked()
    {
        _rules.Setup(r => r.ChannelExistsAsync(Channel, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _invites.Setup(i => i.CreateAsync(It.Is<NewAlertInvite>(n => n.PermissionScope == "view_only"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Record(scope: "view_only"));

        var result = await Controller(Caller).CreateInvite(
            new CreateAlertInviteRequest { AlertRuleChannelId = Channel, PermissionScope = "view_only" }, CancellationToken.None);

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Fact]
    public async Task CreateInvite_refusesAMissingChannelAndAnUnknownCaller()
    {
        _rules.Setup(r => r.ChannelExistsAsync(Channel, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var missing = await Controller(Caller).CreateInvite(
            new CreateAlertInviteRequest { AlertRuleChannelId = Channel }, CancellationToken.None);
        missing.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);

        _rules.Setup(r => r.ChannelExistsAsync(Channel, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var anonymous = await Controller().CreateInvite(
            new CreateAlertInviteRequest { AlertRuleChannelId = Channel }, CancellationToken.None);
        anonymous.Result.Should().BeOfType<UnauthorizedResult>();
    }

    [Fact]
    public async Task ValidateInvite_answersByTheStateOfTheInvite()
    {
        _invites.Setup(i => i.FindByTokenAsync("none", It.IsAny<CancellationToken>())).ReturnsAsync((AlertInviteRecord?)null);
        _invites.Setup(i => i.FindByTokenAsync("used", It.IsAny<CancellationToken>())).ReturnsAsync(Record(used: true));
        _invites.Setup(i => i.FindByTokenAsync("old", It.IsAny<CancellationToken>())).ReturnsAsync(Record(expires: Now.UtcDateTime.AddSeconds(-1)));
        _invites.Setup(i => i.FindByTokenAsync("edge", It.IsAny<CancellationToken>())).ReturnsAsync(Record(expires: Now.UtcDateTime));
        _invites.Setup(i => i.FindByTokenAsync("live", It.IsAny<CancellationToken>())).ReturnsAsync(Record());
        var controller = Controller();

        (await controller.ValidateInvite("none", CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
        (await controller.ValidateInvite("used", CancellationToken.None)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(410);
        (await controller.ValidateInvite("old", CancellationToken.None)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(410);
        (await controller.ValidateInvite("edge", CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.ValidateInvite("live", CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [InlineData(AlertInviteRedemption.Redeemed, 204)]
    [InlineData(AlertInviteRedemption.NotFound, 404)]
    [InlineData(AlertInviteRedemption.AlreadyRedeemed, 410)]
    [InlineData(AlertInviteRedemption.Expired, 410)]
    [InlineData(AlertInviteRedemption.NoSubject, 401)]
    public async Task RedeemInvite_answersWhatTheRepositoryDid(AlertInviteRedemption did, int status)
    {
        _invites.Setup(i => i.RedeemAsync("tok", Caller, Now.UtcDateTime, It.IsAny<CancellationToken>())).ReturnsAsync(did);

        var result = await Controller(Caller).RedeemInvite("tok", CancellationToken.None);

        ((IStatusCodeActionResult)result).StatusCode.Should().Be(status);
    }

    [Theory]
    [InlineData(AlertInviteRevocation.Revoked, 204)]
    [InlineData(AlertInviteRevocation.NotFound, 404)]
    [InlineData(AlertInviteRevocation.AlreadyRedeemed, 409)]
    public async Task RevokeInvite_answersWhatTheRepositoryDid(AlertInviteRevocation did, int status)
    {
        var id = Guid.NewGuid();
        _invites.Setup(i => i.RevokeAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(did);

        var result = await Controller(Caller).RevokeInvite(id, CancellationToken.None);

        ((IStatusCodeActionResult)result).StatusCode.Should().Be(status);
    }

    [Theory]
    [InlineData(AlertInviteRedemption.AlreadyRedeemed, "Invite has already been redeemed")]
    [InlineData(AlertInviteRedemption.Expired, "Invite has expired")]
    public async Task RedeemInvite_saysWhyTheInviteIsGone(AlertInviteRedemption did, string detail)
    {
        _invites.Setup(i => i.RedeemAsync("tok", Caller, Now.UtcDateTime, It.IsAny<CancellationToken>())).ReturnsAsync(did);

        var result = await Controller(Caller).RedeemInvite("tok", CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be(detail);
        problem.Title.Should().Be("Gone");
    }

    [Fact]
    public async Task RevokeInvite_saysWhyARedeemedInviteStays()
    {
        var id = Guid.NewGuid();
        _invites.Setup(i => i.RevokeAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(AlertInviteRevocation.AlreadyRedeemed);

        var result = await Controller(Caller).RevokeInvite(id, CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("Cannot revoke an already-redeemed invite");
        problem.Title.Should().Be("Conflict");
    }
}
