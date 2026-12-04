using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Middleware.Handlers;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Middleware;

/// <summary>
/// <see cref="AuthenticationMiddleware"/> types a session by the kind of account its subject is, on a
/// site and off one, however the session was presented and whatever its token carries.
/// </summary>
[Trait("Category", "Unit")]
public class RemoteSessionTypingTests
{
    private static readonly Guid TenantId = Guid.CreateVersion7();

    public static TheoryData<AuthType, bool> Sessions => new()
    {
        { AuthType.SessionCookie, true },
        { AuthType.SessionCookie, false },
        { AuthType.LegacyJwt, true },
        { AuthType.LegacyJwt, false },
    };

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task ASessionOfARemoteAccount_IsARemoteSession_WithNothingItsTokenCarried(AuthType presented, bool onASite)
    {
        var subject = SubjectEntity.NewRemote(Guid.CreateVersion7(), "Follower");
        subject.IsPlatformAdmin = true;

        var context = await RunAsync(Presented(presented, subject.Id), subject, onASite);

        var auth = context.GetAuthContext()!;
        auth.IsAuthenticated.Should().BeTrue();
        auth.AuthType.Should().Be(AuthType.RemoteSession);
        auth.SubjectId.Should().Be(subject.Id);
        auth.Roles.Should().BeEmpty();
        auth.Permissions.Should().BeEmpty();
        auth.Scopes.Should().BeEmpty();
        auth.IsPlatformAdmin.Should().BeFalse();
        context.GetGrantedScopes().Should().BeEmpty();
        context.User.FindAll(ClaimTypes.Role).Should().BeEmpty();
        context.User.FindAll("permission").Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task ASessionOfALocalAccount_KeepsItsTypeAndWhatItCarried(AuthType presented, bool onASite)
    {
        var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Owner", IsPlatformAdmin = true };

        var context = await RunAsync(Presented(presented, subject.Id), subject, onASite);

        var auth = context.GetAuthContext()!;
        auth.AuthType.Should().Be(presented);
        auth.Roles.Should().Equal("admin");
        auth.IsPlatformAdmin.Should().BeTrue();
    }

    /// <summary>
    /// Off a site nothing but the subject's row says whose session it is, and a handed-off session
    /// carries no standing that would have had the row read before.
    /// </summary>
    [Fact]
    public async Task AHandedOffSessionOfARemoteAccount_OffASite_IsARemoteSession()
    {
        var subject = SubjectEntity.NewRemote(Guid.CreateVersion7(), "Follower");
        var presented = Presented(AuthType.SessionCookie, subject.Id);
        presented.IsHandedOff = true;

        var context = await RunAsync(presented, subject, onASite: false);

        context.GetAuthContext()!.AuthType.Should().Be(AuthType.RemoteSession);
    }

    [Fact]
    public async Task ASessionWhoseSubjectHasNoRow_OffASite_IsNoAccountHoldersSession()
    {
        var context = await RunAsync(Presented(AuthType.SessionCookie, Guid.CreateVersion7()), subject: null, onASite: false);

        context.GetAuthContext()!.AuthType.Should().Be(AuthType.RemoteSession);
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    public async Task ACredentialThatIsNoSession_KeepsItsType(AuthType presented)
    {
        var subject = SubjectEntity.NewRemote(Guid.CreateVersion7(), "Follower");

        var context = await RunAsync(Presented(presented, subject.Id), subject, onASite: true);

        context.GetAuthContext()!.AuthType.Should().Be(presented, "a delegated credential is already bounded by its scopes");
    }

    private static AuthContext Presented(AuthType authType, Guid subjectId) => new()
    {
        IsAuthenticated = true,
        AuthType = authType,
        SubjectId = subjectId,
        SubjectName = "Presented",
        Roles = ["admin"],
        Permissions = ["*"],
        SessionId = "family",
    };

    private sealed class StubHandler(AuthContext authContext) : IAuthHandler
    {
        public int Priority => 50;

        public string Name => "Stub";

        public Task<AuthResult> AuthenticateAsync(HttpContext httpContext) =>
            Task.FromResult(AuthResult.Success(authContext));
    }

    private static async Task<DefaultHttpContext> RunAsync(AuthContext presented, SubjectEntity? subject, bool onASite)
    {
        var dbName = $"remote_session_typing_{Guid.NewGuid()}";
        var services = new ServiceCollection();
        services.AddScoped<ICategoryReadContext>(_ => new CategoryReadContext());
        services.AddScoped(_ => TestDbContextFactory.CreateInMemoryContext(dbName).AsFactory());
        services.AddTransient<ITenantMembershipRepository, TenantMembershipRepository>();
        services.AddTransient<ISubjectRepository, SubjectRepository>();
        services.AddSingleton(AccountLinkRoutes.Off);
        services.AddSingleton(TimeProvider.System);
        var provider = services.BuildServiceProvider();

        using (var seedScope = provider.CreateScope())
        {
            await using var db = await seedScope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            if (subject is not null)
            {
                db.Subjects.Add(subject);
                db.TenantMembers.Add(new TenantMemberEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = TenantId, SubjectId = subject.Id, DirectPermissions = ["*"],
                });
            }
            await db.SaveChangesAsync();
        }

        var context = new DefaultHttpContext { RequestServices = provider };
        if (onASite)
            context.Items["TenantContext"] = new TenantContext(TenantId, "site", "Site", true, false);

        var middleware = new AuthenticationMiddleware(
            next: _ => Task.CompletedTask,
            logger: NullLogger<AuthenticationMiddleware>.Instance,
            handlers: [new StubHandler(presented)],
            environment: Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Production"),
            publicAccessCacheService: null!,
            oidcOptions: Options.Create(new OidcOptions()),
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        await middleware.InvokeAsync(context);
        return context;
    }
}
