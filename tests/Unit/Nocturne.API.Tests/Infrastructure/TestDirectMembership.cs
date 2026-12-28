using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>The real <see cref="DirectMembership"/> over a test's contexts, with an inert or real default for what a test does not name.</summary>
public static class TestDirectMembership
{
    public static DirectMembership Build(
        INocturneDbContextFactory contexts,
        TimeProvider time,
        GrantRevocationService? revocation = null,
        IAccountLinkRoute? linkRoute = null,
        TeamStaffAnnouncer? announcer = null) =>
        new(
            contexts,
            linkRoute ?? AccountLinkRoutes.Off,
            revocation ?? new GrantRevocationService(
                new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())),
                new MemoryCache(new MemoryCacheOptions())),
            announcer ?? InertTeamStaff.Announcer(),
            time);
}
