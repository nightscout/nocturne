using Nocturne.API.Tests.Services.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The real <see cref="TenantService"/> over a test's contexts. Every dependency a test does not name is an
/// inert or real default.
/// </summary>
public static class TestTenantService
{
    public static TenantService Over(NocturneDbContext db) => Build(db.AsFactory());

    /// <param name="contexts">What the service itself opens contexts from.</param>
    /// <param name="repositoryContexts">What the default repositories read through, <paramref name="contexts"/> by default.</param>
    /// <param name="time">The service's clock only: the default repositories always use <see cref="TimeProvider.System"/>.</param>
    /// <param name="linkRoute">The service's route only: the default repositories always use <see cref="AccountLinkRoutes.Off"/>.</param>
    public static TenantService Build(
        INocturneDbContextFactory contexts,
        INocturneDbContextFactory? repositoryContexts = null,
        ITenantRepository? tenants = null,
        ITenantMembershipRepository? members = null,
        ISubjectRepository? subjects = null,
        IMemoryCache? cache = null,
        OperatorConfiguration? config = null,
        IHttpClientFactory? httpClients = null,
        ITenantRoleService? roles = null,
        GrantRevocationService? revocation = null,
        TimeProvider? time = null,
        IAccountLinkRoute? linkRoute = null,
        TeamStaffAnnouncer? announcer = null,
        ConfiguredOidcProviderIds? configuredProviders = null)
    {
        var repositories = repositoryContexts ?? contexts;
        return new TenantService(
            contexts,
            tenants ?? new TenantRepository(repositories),
            members ?? new TenantMembershipRepository(repositories, AccountLinkRoutes.Off),
            subjects ?? new SubjectRepository(repositories, AccountLinkRoutes.Off, time: TimeProvider.System),
            cache ?? new MemoryCache(new MemoryCacheOptions()),
            Options.Create(config ?? new OperatorConfiguration()),
            httpClients ?? Mock.Of<IHttpClientFactory>(),
            roles ?? Mock.Of<ITenantRoleService>(),
            revocation ?? new GrantRevocationService(
                new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())),
                new MemoryCache(new MemoryCacheOptions())),
            time ?? TimeProvider.System,
            NullLogger<TenantService>.Instance,
            linkRoute ?? AccountLinkRoutes.Off,
            announcer ?? InertTeamStaff.Announcer(),
            configuredProviders ?? new ConfiguredOidcProviderIds());
    }
}
