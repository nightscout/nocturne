using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Identity;

public class MemberInviteRoleGrantRefusalTests
{
    private static MemberInviteService ServiceRefusingRolesWith(RoleGrantValidation refusal)
    {
        var roles = new Mock<ITenantRoleService>();
        roles
            .Setup(r => r.ValidateRoleGrantAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(refusal);

        return new MemberInviteService(
            Mock.Of<ITenantMembershipRepository>(),
            Mock.Of<IMemberInviteRepository>(),
            Mock.Of<ISubjectRepository>(),
            Mock.Of<INocturneDbContextFactory>(),
            Mock.Of<IJwtService>(),
            roles.Object,
            new FakeTimeProvider(),
            NullLogger<MemberInviteService>.Instance,
            AccountLinkRoutes.Off,
            new GrantRevocationService(
                new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())),
                new MemoryCache(new MemoryCacheOptions())),
            InertTeamStaff.Announcer(new Mock<ITeamRepository>()));
    }

    private static Task CreateInviteAsync(MemberInviteService service) =>
        service.CreateInviteAsync(
            Guid.NewGuid(), Guid.NewGuid(), [Scope.FullAccess], [Guid.NewGuid()], accessEndsAt: null,
            "https://app.nocturnecgm.com");

    [Fact]
    public async Task ARefusedRoleGrantSaysWhyWhenTheValidationGaveAReason()
    {
        var service = ServiceRefusingRolesWith(
            new RoleGrantValidation(false, RoleGrantValidation.ForeignRole, "One or more role IDs do not belong to this tenant."));

        var act = () => CreateInviteAsync(service);

        (await act.Should().ThrowAsync<InputRefusedException>())
            .WithMessage("One or more role IDs do not belong to this tenant.");
    }

    [Fact]
    public async Task ARefusedRoleGrantWithNoReasonStillRefusesTheInvite()
    {
        var service = ServiceRefusingRolesWith(new RoleGrantValidation(false, null, null));

        var act = () => CreateInviteAsync(service);

        (await act.Should().ThrowAsync<InputRefusedException>())
            .WithMessage("You cannot grant these roles.");
    }
}
