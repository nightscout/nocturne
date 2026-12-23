using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// The offered identity is a question only to the account it was offered to, and only that account's
/// answer, given in its own session, adds it or ends the offer.
/// </summary>
[Trait("Category", "Unit")]
public class PendingIdentityLinkControllerTests
{
    private const string SecureCookie = "__Host-Nocturne.PendingIdentityLink";
    private const string PlainCookie = ".Nocturne.PendingIdentityLink";
    private const string Address = "member@example.com";

    private readonly TenantContext _tenant = new(Guid.NewGuid(), "erik", "Erik", IsActive: true, IsDemo: false);
    private readonly Guid _memberId = Guid.NewGuid();
    private readonly InMemoryPendingIdentityLinks _links = new();
    private readonly Mock<ISubjectService> _subjectService = new();
    private readonly PendingIdentityLinkService _service;
    private readonly OidcProvider _gitHub = new()
    {
        Id = Guid.NewGuid(), Name = "GitHub", IssuerUrl = "https://github.com", ClientId = "nocturne",
        IsEnabled = true, TrustEmailForAccountMatching = true,
    };

    public PendingIdentityLinkControllerTests()
    {
        var account = new SubjectRecord(
            _memberId, "Member", null, Address, DateTime.UtcNow.AddDays(-3), null, IsActive: true,
            IsSystemSubject: false, IsDemoSubject: false, SubjectKind.Local, IsPlatformAdmin: false, "Approved",
            null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null, []);
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.GetAsync(_memberId, It.IsAny<CancellationToken>())).ReturnsAsync(account);
        subjects
            .Setup(s => s.FindMembersByConfirmedEmailAsync(_tenant.TenantId, Address, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([account]);
        var providers = new Mock<IOidcProviderService>();
        providers.Setup(p => p.GetProviderByIdAsync(_gitHub.Id)).ReturnsAsync(_gitHub);
        AttachAnswers(OidcLinkOutcome.Created);

        _service = PendingIdentityLinks.Build(_links, subjects.Object, _subjectService.Object, providers.Object);
    }

    private void AttachAnswers(OidcLinkOutcome outcome) =>
        _subjectService
            .Setup(s => s.AttachOidcIdentityAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()))
            .ReturnsAsync((outcome, outcome is OidcLinkOutcome.AlreadyLinkedToOther ? null : Guid.NewGuid()));

    private void VerifyAttached(Times times) =>
        _subjectService.Verify(s => s.AttachOidcIdentityAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<bool>(), It.IsAny<OidcAccountName?>(), It.IsAny<string?>(), It.IsAny<OidcLinkAudit?>()), times);

    private async Task<string> OfferAsync() =>
        (await _service.OfferAsync(
            _gitHub, new ProvedIdentity("github-42", Address, EmailVerified: true, AccountName: new OidcAccountName("octocat", null)), _tenant.TenantId))!.Token;

    private Guid OfferId => _links.Stored.Keys.Single();

    private PendingIdentityLinkController Controller(
        AuthContext? caller, string? token, string cookie = SecureCookie, bool secure = true)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = TestRequestServices.Build(clamped: false, s => s.AddActiveSubjects()),
        };
        if (token is not null)
            http.Request.Headers.Cookie = $"{cookie}={token}";
        if (caller is not null)
            http.Items["AuthContext"] = caller;
        http.SetTenantContext(_tenant);
        return new PendingIdentityLinkController(
            _service, Options.Create(new OidcOptions { Cookie = new CookieSettings { Secure = secure } }))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static AuthContext Session(Guid subjectId, AuthType type = AuthType.SessionCookie, bool handedOff = false) =>
        new()
        {
            IsAuthenticated = true, AuthType = type, SubjectId = subjectId, SessionId = LiveSession.Id, IsHandedOff = handedOff,
        };

    private static async Task<PendingIdentityLinkDto?> GetAsync(PendingIdentityLinkController controller) =>
        (await controller.Get(CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<PendingIdentityLinkResponse>().Which.Offer;

    private static string SetCookie(ControllerBase controller) => controller.Response.Headers.SetCookie.ToString();

    private static int? StatusOf(IActionResult result) => result switch
    {
        ObjectResult problem => problem.StatusCode,
        StatusCodeResult plain => plain.StatusCode,
        _ => null,
    };

    // --- What each caller reads ---

    [Fact]
    public async Task The_offered_account_signed_in_reads_the_question()
    {
        var token = await OfferAsync();

        (await GetAsync(Controller(Session(_memberId), token))).Should().BeEquivalentTo(new PendingIdentityLinkDto
        {
            ProviderName = "GitHub",
            Question = new PendingIdentityLinkQuestion { OfferId = OfferId, LoginName = "octocat", Email = Address },
        });
    }

    [Fact]
    public async Task A_caller_who_is_not_signed_in_reads_the_provider_only_and_keeps_the_offer()
    {
        var token = await OfferAsync();
        var controller = Controller(caller: null, token);

        (await GetAsync(controller)).Should().BeEquivalentTo(new PendingIdentityLinkDto { ProviderName = "GitHub" });

        SetCookie(controller).Should().BeEmpty();
        _links.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task A_session_opened_from_a_sign_in_link_is_not_asked()
    {
        var token = await OfferAsync();

        (await GetAsync(Controller(Session(_memberId, handedOff: true), token)))!.Question.Should().BeNull();
    }

    [Fact]
    public async Task Another_account_reads_none_and_the_offer_stays_for_its_owner()
    {
        var token = await OfferAsync();
        var controller = Controller(Session(Guid.NewGuid()), token);

        (await GetAsync(controller)).Should().BeNull();

        SetCookie(controller).Should().BeEmpty();
        _links.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task An_offer_that_has_ended_reads_as_none_and_its_cookie_goes()
    {
        var token = await OfferAsync();
        _links.Stored.Clear();
        var controller = Controller(Session(_memberId), token);

        (await GetAsync(controller)).Should().BeNull();

        SetCookie(controller).Should().StartWith($"{SecureCookie}=;").And.Contain("secure").And.Contain("path=/");
    }

    [Fact]
    public async Task With_no_cookie_there_is_none()
    {
        var controller = Controller(Session(_memberId), token: null);

        (await GetAsync(controller)).Should().BeNull();

        SetCookie(controller).Should().BeEmpty();
    }

    /// <summary>Only this host can set the prefixed name, so the plain one says nothing.</summary>
    [Fact]
    public async Task Where_cookies_are_secure_the_plain_name_is_not_read()
    {
        var token = await OfferAsync();

        (await GetAsync(Controller(Session(_memberId), token, PlainCookie))).Should().BeNull();
        StatusOf(await Controller(Session(_memberId), token, PlainCookie).Add(new PendingIdentityLinkAnswer { OfferId = OfferId }))
            .Should().Be(StatusCodes.Status404NotFound);
        (await GetAsync(Controller(Session(_memberId), token, PlainCookie, secure: false))).Should().NotBeNull();
    }

    // --- The answers ---

    [Fact]
    public async Task Adding_attaches_the_identity_and_ends_the_cookie()
    {
        var token = await OfferAsync();
        var controller = Controller(Session(_memberId), token);

        var result = await controller.Add(new PendingIdentityLinkAnswer { OfferId = OfferId });

        result.Should().BeOfType<NoContentResult>();
        VerifyAttached(Times.Once());
        SetCookie(controller).Should().StartWith($"{SecureCookie}=;");
    }

    [Fact]
    public async Task Declining_attaches_nothing_deletes_the_offer_and_ends_the_cookie()
    {
        var token = await OfferAsync();
        var controller = Controller(Session(_memberId), token);

        var result = await controller.Decline(new PendingIdentityLinkAnswer { OfferId = OfferId });

        result.Should().BeOfType<NoContentResult>();
        VerifyAttached(Times.Never());
        _links.Stored.Should().BeEmpty();
        SetCookie(controller).Should().StartWith($"{SecureCookie}=;");
    }

    [Fact]
    public async Task An_identity_another_account_took_meanwhile_is_a_conflict_that_ends_the_cookie()
    {
        var token = await OfferAsync();
        AttachAnswers(OidcLinkOutcome.AlreadyLinkedToOther);
        var controller = Controller(Session(_memberId), token);

        StatusOf(await controller.Add(new PendingIdentityLinkAnswer { OfferId = OfferId }))
            .Should().Be(StatusCodes.Status409Conflict);
        SetCookie(controller).Should().StartWith($"{SecureCookie}=;");
    }

    [Fact]
    public async Task Another_account_cannot_answer()
    {
        var token = await OfferAsync();
        var answer = new PendingIdentityLinkAnswer { OfferId = OfferId };

        StatusOf(await Controller(Session(Guid.NewGuid()), token).Add(answer)).Should().Be(StatusCodes.Status404NotFound);
        StatusOf(await Controller(Session(Guid.NewGuid()), token).Decline(answer)).Should().Be(StatusCodes.Status404NotFound);

        VerifyAttached(Times.Never());
        _links.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task A_session_that_has_ended_adds_nothing()
    {
        var token = await OfferAsync();
        var ended = Session(_memberId);
        ended.SessionId = "ended-session";

        StatusOf(await Controller(ended, token).Add(new PendingIdentityLinkAnswer { OfferId = OfferId }))
            .Should().Be(StatusCodes.Status401Unauthorized);

        VerifyAttached(Times.Never());
        _links.Stored.Should().ContainSingle();
    }

    /// <summary>
    /// A share's viewer and a person holding only a recovery session carry no account, a remote
    /// person's account is on another server, and an operator or a key is not the account. A session
    /// redeemed from a login code stops at the filter
    /// (<see cref="Authorization.RequireInteractiveSessionTests"/>).
    /// </summary>
    public static TheoryData<AuthType?> NotTheAccount => new()
    {
        null, AuthType.RemoteSession, AuthType.PlatformAccess, AuthType.ApiKey, AuthType.InstanceKey,
    };

    [Theory]
    [MemberData(nameof(NotTheAccount))]
    public async Task A_caller_that_is_not_the_account_cannot_answer(AuthType? type)
    {
        var token = await OfferAsync();
        var answer = new PendingIdentityLinkAnswer { OfferId = OfferId };
        var caller = type is { } t ? Session(_memberId, t) : new AuthContext { IsAuthenticated = false };
        var controller = Controller(caller, $"{token}; {RecoverySession.CookieName}=code");

        StatusOf(await controller.Add(answer)).Should().Be(StatusCodes.Status401Unauthorized);
        StatusOf(await controller.Decline(answer)).Should().Be(StatusCodes.Status401Unauthorized);

        VerifyAttached(Times.Never());
        _links.Stored.Should().ContainSingle();
    }
}
