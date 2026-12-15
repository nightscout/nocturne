using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// <c>GET /api/v4/me/tenants</c> and its overview both answer for the caller's own subject. A
/// credential that carries no subject is a member of nothing, which is an empty answer rather
/// than a rejected credential.
/// </summary>
[Trait("Category", "Unit")]
public class MyTenantsControllerTests
{
    private readonly Mock<ITenantService> _tenantService = new();
    private readonly Mock<ITenantOverviewService> _overviewService = new();
    private readonly Mock<IFlagRuleCatalogue> _catalogue = new();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    [Theory]
    [MemberData(nameof(SubjectlessCredentials))]
    public async Task A_subjectless_session_belongs_to_no_tenant_and_is_not_rejected(
        AuthType authType)
    {
        var controller = CreateController(Subjectless(authType));

        var result = await controller.GetMyTenants(ct: CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IEnumerable<TenantDto>>()
            .Which.Should().BeEmpty();
        _tenantService.Verify(
            s => s.GetTenantsForSubjectAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [MemberData(nameof(SubjectlessCredentials))]
    public async Task A_subjectless_session_gets_an_empty_overview_and_is_not_rejected(
        AuthType authType)
    {
        var controller = CreateController(Subjectless(authType));

        var result = await controller.GetOverview(new(null, null, null), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TenantOverviewResponse>()
            .Which.Tenants.Should().BeEmpty();
        _overviewService.Verify(
            s => s.GetOverviewAsync(
                It.IsAny<Guid>(),
                It.IsAny<OverviewRuleSet>(), It.IsAny<PeopleQuery>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(14)]
    [InlineData(30)]
    [InlineData(90)]
    public async Task A_review_is_read_for_a_supported_period(int days)
    {
        var review = new TenantReviewResponse(default, default, default, default, [], 0, new(54, 70, 180, 250, 70), 70);
        _overviewService
            .Setup(s => s.GetReviewAsync(
                _subjectId, days, It.IsAny<OverviewRuleSet>(), It.IsAny<PeopleQuery>(),
                false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(review);

        var result = await CreateController(Member()).GetReview(new(null, days, null, null), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(review);
    }

    [Theory]
    [InlineData(-14)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(15)]
    [InlineData(60)]
    [InlineData(91)]
    [InlineData(365)]
    public async Task A_review_of_any_other_period_is_refused_and_nothing_is_read(int days)
    {
        var result = await CreateController(Member()).GetReview(new(null, days, null, null), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _overviewService.Verify(
            s => s.GetReviewAsync(
                It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<OverviewRuleSet>(), It.IsAny<PeopleQuery>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [MemberData(nameof(SubjectlessCredentials))]
    public async Task A_subjectless_session_is_answered_by_the_service_with_no_subject(AuthType authType)
    {
        var review = new TenantReviewResponse(default, default, default, default, [], 0, new(54, 70, 180, 250, 70), 70);
        _overviewService
            .Setup(s => s.GetReviewAsync(
                null, 14, It.IsAny<OverviewRuleSet>(), It.IsAny<PeopleQuery>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(review);

        var result = await CreateController(Subjectless(authType)).GetReview(new(null, 14, null, null), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(review);
    }

    [Fact]
    public async Task A_group_asked_for_is_read_as_that_group_and_everyone_is_not_read()
    {
        var group = Guid.CreateVersion7();
        var overview = new TenantOverviewResponse([], 2, 0, []);
        _overviewService
            .Setup(s => s.GetGroupOverviewAsync(
                _subjectId, group, OverviewRuleSet.All, It.IsAny<PeopleQuery>(), false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);

        var result = await CreateController(Member()).GetOverview(new(group, OverviewRuleSet.All, null), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(overview);
        _overviewService.Verify(
            s => s.GetOverviewAsync(
                It.IsAny<Guid>(),
                It.IsAny<OverviewRuleSet>(), It.IsAny<PeopleQuery>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, null, false)]
    [InlineData(true, true, true)]
    public async Task An_overview_carries_goals_only_when_the_request_asks_for_them(bool ofAGroup, bool? asked, bool expected)
    {
        var group = Guid.CreateVersion7();
        var overview = new TenantOverviewResponse([], ofAGroup ? 0 : null, 0, []);
        _overviewService
            .Setup(s => s.GetOverviewAsync(
                _subjectId, OverviewRuleSet.Fixed, It.IsAny<PeopleQuery>(), false,
                It.IsAny<CancellationToken>(), expected))
            .ReturnsAsync(overview);
        _overviewService
            .Setup(s => s.GetGroupOverviewAsync(
                _subjectId, group, OverviewRuleSet.Fixed, It.IsAny<PeopleQuery>(), false,
                It.IsAny<CancellationToken>(), expected))
            .ReturnsAsync(overview);

        var result = await CreateController(Member())
            .GetOverview(new(ofAGroup ? group : null, null, null) { Goals = asked }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(overview);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_person_read_carries_goals_only_when_asked(bool goals)
    {
        var tenantId = Guid.NewGuid();
        var detail = new TenantPersonDetail(
            new TenantOverviewItem(
                tenantId, "family", "Family", null, null, GlucoseStatus.Unknown,
                new TenantOverviewThresholds(55, 80, 180, 260), null, null, [], null, null, null, [], null),
            [], null, default, default);
        _overviewService
            .Setup(s => s.GetPersonAsync(
                _subjectId, tenantId,
                OverviewRuleSet.Fixed, false, It.IsAny<CancellationToken>(), goals))
            .ReturnsAsync(detail);

        var result = await CreateController(Member()).GetPerson(tenantId, null, goals, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(detail);
    }

    public static TheoryData<bool, OverviewRuleSet?, OverviewRuleSet> RuleSets => new()
    {
        { false, null, OverviewRuleSet.Fixed },
        { false, OverviewRuleSet.Fixed, OverviewRuleSet.Fixed },
        { false, OverviewRuleSet.Team, OverviewRuleSet.Team },
        { false, OverviewRuleSet.All, OverviewRuleSet.All },
        { true, null, OverviewRuleSet.Fixed },
        { true, OverviewRuleSet.Fixed, OverviewRuleSet.Fixed },
        { true, OverviewRuleSet.Team, OverviewRuleSet.Team },
        { true, OverviewRuleSet.All, OverviewRuleSet.All },
    };

    [Theory]
    [MemberData(nameof(RuleSets))]
    public async Task An_overview_of_everyone_or_a_group_judges_the_rules_it_names_and_the_fixed_set_when_it_names_none(
        bool ofAGroup, OverviewRuleSet? rules, OverviewRuleSet expected)
    {
        var group = Guid.CreateVersion7();
        var overview = new TenantOverviewResponse([], ofAGroup ? 0 : null, 4, []);
        _overviewService
            .Setup(s => s.GetOverviewAsync(
                _subjectId, expected, It.IsAny<PeopleQuery>(), false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);
        _overviewService
            .Setup(s => s.GetGroupOverviewAsync(
                _subjectId, group, expected, It.IsAny<PeopleQuery>(), false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);

        var result = await CreateController(Member()).GetOverview(new(ofAGroup ? group : null, rules, null), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(overview);
    }

    [Fact]
    public async Task An_overview_or_review_whose_fact_filter_the_catalogue_refuses_is_a_validation_problem_and_nothing_is_read()
    {
        _catalogue.Setup(c => c.CheckFacts(It.IsAny<PeopleQuery>()))
            .Returns(new Dictionary<string, string[]> { ["query.filters[0].field"] = ["Send a fact a flag rule can name."] });

        var overview = await CreateController(Member()).GetOverview(new(null, null, null), CancellationToken.None);
        var review = await CreateController(Member()).GetReview(new(null, 14, null, null), CancellationToken.None);

        foreach (var result in new[] { overview.Result, review.Result })
            result.ShouldWriteBody("""
                {
                  "title": "One or more validation errors occurred.",
                  "status": 400,
                  "errors": { "query.filters[0].field": ["Send a fact a flag rule can name."] }
                }
                """);
        _overviewService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_group_the_caller_is_not_in_is_not_found()
    {
        var result = await CreateController(Member()).GetOverview(new(Guid.CreateVersion7(), null, null), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [MemberData(nameof(SubjectlessCredentials))]
    public async Task A_subjectless_session_has_no_groups_and_asking_for_one_is_not_found(AuthType authType)
    {
        var controller = CreateController(Subjectless(authType));

        (await controller.GetGroups(CancellationToken.None)).Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IEnumerable<StaffGroup>>().Which.Should().BeEmpty();
        (await controller.GetOverview(new(Guid.CreateVersion7(), null, null), CancellationToken.None)).Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await controller.GetReview(new(Guid.CreateVersion7(), 14, null, null), CancellationToken.None)).Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _overviewService.VerifyNoOtherCalls();
    }

    public static TheoryData<AuthType> TenantBoundCredentials()
    {
        var refused = new HashSet<AuthType>
        {
            AuthType.OAuthAccessToken,
            AuthType.DirectGrant,
            AuthType.ApiKey,
            AuthType.PlatformAccess,
            AuthType.RemoteSession,
        };
        foreach (var type in Enum.GetValues<AuthType>())
            if (!MemberScopeResolver.UnscopedCredentialTypes.Contains(type))
                refused.Add(type);

        var data = new TheoryData<AuthType>();
        foreach (var type in refused)
            data.Add(type);
        return data;
    }

    /// <summary>
    /// A credential that names a subject and is not their own login (an api-secret, a direct grant, a scoped
    /// token) is refused every answer that spans the subject's tenants, and nothing is read.
    /// </summary>
    [Theory]
    [MemberData(nameof(TenantBoundCredentials))]
    public async Task A_credential_that_is_not_the_persons_own_login_is_refused_every_cross_tenant_read(AuthType authType)
    {
        var controller = CreateController(new AuthContext { IsAuthenticated = true, AuthType = authType, SubjectId = _subjectId });
        var group = Guid.CreateVersion7();

        var refusals = new[]
        {
            await controller.GetGroups(CancellationToken.None),
            (await controller.GetOverview(new(null, null, null), CancellationToken.None)).Result!,
            (await controller.GetOverview(new(group, null, null), CancellationToken.None)).Result!,
            (await controller.GetReview(new(null, 14, null, null), CancellationToken.None)).Result!,
            (await controller.GetPerson(Guid.NewGuid(), null, ct: CancellationToken.None)).Result!,
            (await controller.GetPersonReview(Guid.NewGuid(), 14, CancellationToken.None)).Result!,
        };

        refusals.Should().AllBeOfType<StatusCodeResult>()
            .Which.Should().OnlyContain(r => r.StatusCode == StatusCodes.Status403Forbidden);
        _overviewService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    public async Task A_persons_own_login_reads_their_groups(AuthType authType)
    {
        IReadOnlyList<StaffGroup> groups = [new(Guid.CreateVersion7(), "Birch cabin", "Camp", false)];
        _overviewService.Setup(s => s.GetGroupsAsync(_subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(groups);

        (await CreateController(new AuthContext { IsAuthenticated = true, AuthType = authType, SubjectId = _subjectId })
                .GetGroups(CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(groups);
    }

    [Fact]
    public async Task A_members_groups_are_the_services()
    {
        IReadOnlyList<StaffGroup> groups = [new(Guid.CreateVersion7(), "Birch cabin", "Camp", false)];
        _overviewService.Setup(s => s.GetGroupsAsync(_subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(groups);

        (await CreateController(Member()).GetGroups(CancellationToken.None)).Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().Be(groups);
    }

    [Fact]
    public async Task A_review_of_a_group_is_read_for_that_group_and_one_the_caller_is_not_in_is_not_found()
    {
        var group = Guid.CreateVersion7();
        var review = new TenantReviewResponse(default, default, default, default, [], 0, new(54, 70, 180, 250, 70), 70);
        _overviewService
            .Setup(s => s.GetGroupReviewAsync(
                _subjectId, group, 30, It.IsAny<OverviewRuleSet>(), It.IsAny<PeopleQuery>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(review);

        (await CreateController(Member()).GetReview(new(group, 30, null, null), CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().Be(review);
        (await CreateController(Member()).GetReview(new(Guid.CreateVersion7(), 30, null, null), CancellationToken.None)).Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _overviewService.Verify(
            s => s.GetReviewAsync(
                It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<OverviewRuleSet>(), It.IsAny<PeopleQuery>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_person_is_read_for_the_named_tenant()
    {
        var tenantId = Guid.NewGuid();
        var detail = new TenantPersonDetail(
            new TenantOverviewItem(
                tenantId, "family", "Family", null, null, GlucoseStatus.Unknown,
                new TenantOverviewThresholds(55, 80, 180, 260), null, null, [], null, null, null, [], null),
            [], null, default, default);
        _overviewService
            .Setup(s => s.GetPersonAsync(
                _subjectId, tenantId,
                OverviewRuleSet.Fixed, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(detail);

        var result = await CreateController(Member()).GetPerson(tenantId, null, ct: CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(detail);
    }

    [Theory]
    [InlineData(null, OverviewRuleSet.Fixed)]
    [InlineData(OverviewRuleSet.Fixed, OverviewRuleSet.Fixed)]
    [InlineData(OverviewRuleSet.Team, OverviewRuleSet.Team)]
    [InlineData(OverviewRuleSet.All, OverviewRuleSet.All)]
    public async Task A_person_read_judges_the_rules_it_names_and_the_fixed_set_when_it_names_none(
        OverviewRuleSet? rules, OverviewRuleSet expected)
    {
        var tenantId = Guid.NewGuid();
        var detail = new TenantPersonDetail(
            new TenantOverviewItem(
                tenantId, "family", "Family", null, null, GlucoseStatus.Unknown,
                new TenantOverviewThresholds(55, 80, 180, 260), null, null, [], null, null, null, [], null),
            [], null, default, default);
        _overviewService
            .Setup(s => s.GetPersonAsync(
                _subjectId, tenantId,
                expected, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(detail);

        var result = await CreateController(Member()).GetPerson(tenantId, rules, ct: CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(detail);
    }

    [Fact]
    public async Task A_person_is_refused_to_an_unauthenticated_caller_and_nothing_is_read()
    {
        var result = await CreateController(AuthContext.Unauthenticated())
            .GetPerson(Guid.NewGuid(), null, ct: CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedResult>();
        VerifyNoPersonRead();
    }

    [Fact]
    public async Task A_person_with_no_tenant_id_is_a_bad_request_and_nothing_is_read()
    {
        var result = await CreateController(Member()).GetPerson(Guid.Empty, null, ct: CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        VerifyNoPersonRead();
    }

    [Fact]
    public async Task A_person_the_service_does_not_return_is_not_found()
    {
        var result = await CreateController(Member()).GetPerson(Guid.NewGuid(), null, ct: CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [MemberData(nameof(SubjectlessCredentials))]
    public async Task A_subjectless_session_is_answered_by_the_service_with_no_subject_for_a_person(
        AuthType authType)
    {
        var tenantId = Guid.NewGuid();

        var result = await CreateController(Subjectless(authType)).GetPerson(tenantId, null, ct: CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _overviewService.Verify(
            s => s.GetPersonAsync(
                null, tenantId,
                It.IsAny<OverviewRuleSet>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_person_review_is_read_for_the_named_tenant_and_period()
    {
        var tenantId = Guid.NewGuid();
        var review = new TenantReviewResponse(default, default, default, default, [], 0, new(54, 70, 180, 250, 70), 70);
        _overviewService
            .Setup(s => s.GetPersonReviewAsync(
                _subjectId, tenantId, 30, false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(review);

        var result = await CreateController(Member()).GetPersonReview(tenantId, 30, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(review);
    }

    [Fact]
    public async Task A_person_review_is_refused_to_an_unauthenticated_caller_and_nothing_is_read()
    {
        var result = await CreateController(AuthContext.Unauthenticated())
            .GetPersonReview(Guid.NewGuid(), 14, CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedResult>();
        VerifyNoPersonReviewRead();
    }

    [Theory]
    [InlineData(true, 14)]
    [InlineData(false, 15)]
    public async Task A_person_review_with_no_tenant_id_or_an_unsupported_period_is_a_bad_request_and_nothing_is_read(
        bool emptyTenant, int days)
    {
        var result = await CreateController(Member())
            .GetPersonReview(emptyTenant ? Guid.Empty : Guid.NewGuid(), days, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        VerifyNoPersonReviewRead();
    }

    [Fact]
    public async Task A_person_review_the_service_does_not_return_is_not_found()
    {
        var result = await CreateController(Member()).GetPersonReview(Guid.NewGuid(), 14, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    private void VerifyNoPersonReviewRead() =>
        _overviewService.Verify(
            s => s.GetPersonReviewAsync(
                It.IsAny<Guid?>(), It.IsAny<Guid>(),
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private void VerifyNoPersonRead() =>
        _overviewService.Verify(
            s => s.GetPersonAsync(
                It.IsAny<Guid?>(), It.IsAny<Guid>(),
                It.IsAny<OverviewRuleSet>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [Theory]
    [MemberData(nameof(SubjectlessCredentials))]
    public async Task A_subjectless_session_is_refused_an_unsupported_period(AuthType authType)
    {
        var result = await CreateController(Subjectless(authType)).GetReview(new(null, 15, null, null), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task A_member_gets_the_tenants_their_subject_belongs_to()
    {
        var tenant = new TenantDto(
            Guid.CreateVersion7(), "sleepy", "Sleepy", true, DateTime.UtcNow);
        _tenantService
            .Setup(s => s.GetTenantsForSubjectAsync(_subjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([tenant]);

        var controller = CreateController(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _subjectId,
        });

        var result = await controller.GetMyTenants(ct: CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IEnumerable<TenantDto>>()
            .Which.Should().ContainSingle().Which.Should().Be(tenant);
    }

    [Fact]
    public async Task Asking_for_reachable_tenants_returns_only_those_the_member_can_go_to()
    {
        var reachable = new TenantDto(
            Guid.CreateVersion7(), "sleepy", "Sleepy", true, DateTime.UtcNow);
        _tenantService
            .Setup(s => s.GetReachableTenantsForSubjectAsync(_subjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([reachable]);

        var controller = CreateController(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _subjectId,
        });

        var result = await controller.GetMyTenants(reachableOnly: true, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IEnumerable<TenantDto>>()
            .Which.Should().ContainSingle().Which.Should().Be(reachable);
        _tenantService.Verify(
            s => s.GetTenantsForSubjectAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static readonly Guid PinnedTenant = Guid.CreateVersion7();

    private void BelongsTo(params Guid[] tenants)
    {
        var dtos = tenants.Select(id => new TenantDto(id, id.ToString("N")[..8], "T", true, DateTime.UtcNow)).ToList();
        _tenantService.Setup(s => s.GetTenantsForSubjectAsync(_subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(dtos);
        _tenantService.Setup(s => s.GetReachableTenantsForSubjectAsync(_subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(dtos);
    }

    private static IEnumerable<Guid> Listed(IActionResult result) =>
        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IEnumerable<TenantDto>>()
            .Which.Select(t => t.Id);

    /// <summary>The credentials a subject is issued for one tenant: a token, a direct grant, its api-secret form, a platform admin's grant.</summary>
    public static TheoryData<AuthType, bool> CredentialsIssuedForOneTenant()
    {
        var data = new TheoryData<AuthType, bool>();
        foreach (var type in new[] { AuthType.OAuthAccessToken, AuthType.DirectGrant, AuthType.ApiKey, AuthType.PlatformAccess })
        {
            data.Add(type, false);
            data.Add(type, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(CredentialsIssuedForOneTenant))]
    public async Task A_credential_issued_for_one_tenant_lists_only_that_tenant(AuthType authType, bool reachableOnly)
    {
        BelongsTo(Guid.CreateVersion7(), PinnedTenant, Guid.CreateVersion7());
        var controller = CreateController(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SubjectId = _subjectId,
            TenantId = PinnedTenant,
        });

        var result = await controller.GetMyTenants(reachableOnly, CancellationToken.None);

        Listed(result).Should().Equal(PinnedTenant);
    }

    [Theory]
    [MemberData(nameof(CredentialsIssuedForOneTenant))]
    public async Task A_credential_issued_for_one_tenant_lists_nothing_where_no_tenant_was_resolved(AuthType authType, bool reachableOnly)
    {
        BelongsTo(Guid.CreateVersion7(), PinnedTenant);
        var controller = CreateController(new AuthContext { IsAuthenticated = true, AuthType = authType, SubjectId = _subjectId });

        var result = await controller.GetMyTenants(reachableOnly, CancellationToken.None);

        Listed(result).Should().BeEmpty();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie, false)]
    [InlineData(AuthType.SessionCookie, true)]
    [InlineData(AuthType.LegacyJwt, false)]
    [InlineData(AuthType.LegacyJwt, true)]
    [InlineData(AuthType.RemoteSession, false)]
    [InlineData(AuthType.RemoteSession, true)]
    public async Task A_session_on_a_tenant_host_lists_every_tenant_of_its_subject(AuthType authType, bool reachableOnly)
    {
        var other = Guid.CreateVersion7();
        BelongsTo(other, PinnedTenant);
        var controller = CreateController(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SubjectId = _subjectId,
            TenantId = PinnedTenant,
        });

        var result = await controller.GetMyTenants(reachableOnly, CancellationToken.None);

        Listed(result).Should().Equal(other, PinnedTenant);
    }

    [Fact]
    public async Task An_unauthenticated_caller_is_rejected()
    {
        var controller = CreateController(AuthContext.Unauthenticated());

        var result = await controller.GetMyTenants(ct: CancellationToken.None);

        result.Should().BeOfType<UnauthorizedResult>();
    }

    /// <summary>
    /// The credentials that authenticate without a subject of their own: a guest session, the
    /// instance key, and the development auto-authentication context, which mints
    /// <see cref="AuthType.ApiKey"/> with no subject.
    /// </summary>
    public static TheoryData<AuthType> SubjectlessCredentials =>
        [AuthType.Guest, AuthType.InstanceKey, AuthType.ApiKey];

    private AuthContext Member() => new()
    {
        IsAuthenticated = true,
        AuthType = AuthType.SessionCookie,
        SubjectId = _subjectId,
    };

    private static AuthContext Subjectless(AuthType authType) => new()
    {
        IsAuthenticated = true,
        AuthType = authType,
        SubjectId = null,
    };

    private MyTenantsController CreateController(AuthContext authContext)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = authContext;

        return new MyTenantsController(
            _tenantService.Object,
            _overviewService.Object,
            _catalogue.Object,
            Options.Create(new OperatorConfiguration()))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
