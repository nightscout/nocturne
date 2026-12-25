using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using Nocturne.Infrastructure.Data.Repositories;

using Nocturne.Core.Contracts.Auth;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// A demo session is handed to any anonymous caller, so the subject behind it is
/// authenticated but stands for no one. The tenantless, subject-scoped endpoints — creating
/// a tenant, accepting an invite, requesting membership — have no tenant to check
/// permissions against, so this filter is the only thing keeping an anonymous visitor from
/// acting as a platform user.
/// </summary>
public class DenyDemoSubjectAttributeTests : IDisposable
{
    private readonly SqliteTestDatabase _db;

    public DenyDemoSubjectAttributeTests()
    {
        _db = TestDbContextFactory.CreateSqlite();
    }

    [Fact]
    public async Task OnAuthorizationAsync_ForbidsADemoSubject()
    {
        var subjectId = SeedSubject(isDemoSubject: true);
        var context = BuildContext(subjectId);

        await new DenyDemoSubjectAttribute().OnAuthorizationAsync(context);

        context.Result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task OnAuthorizationAsync_AllowsAnOrdinarySubject()
    {
        var subjectId = SeedSubject(isDemoSubject: false);
        var context = BuildContext(subjectId);

        await new DenyDemoSubjectAttribute().OnAuthorizationAsync(context);

        context.Result.Should().BeNull();
    }

    [Fact]
    public async Task OnAuthorizationAsync_DefersWhenUnauthenticated()
    {
        // No AuthContext: the endpoint's own [Authorize] decides, not this filter.
        var context = BuildContext(subjectId: null);

        await new DenyDemoSubjectAttribute().OnAuthorizationAsync(context);

        context.Result.Should().BeNull();
    }

    [Fact]
    public async Task OnAuthorizationAsync_ForbidsASubjectThatNoLongerExists()
    {
        // Access tokens are self-contained JWTs with no revocation check, and every demo
        // reset deletes the demo subject — a missing row must not read as "not a demo
        // subject" and be waved through.
        var context = BuildContext(Guid.CreateVersion7());

        await new DenyDemoSubjectAttribute().OnAuthorizationAsync(context);

        context.Result.Should().BeOfType<ForbidResult>();
    }

    /// <summary>
    /// MVC runs authorization filters before the action, so the refusal comes before
    /// <c>Complete</c> spends the visitor's single-use code at Medtronic.
    /// </summary>
    [Theory]
    [InlineData(nameof(CareLinkConnectController.Start))]
    [InlineData(nameof(CareLinkConnectController.Complete))]
    [InlineData(nameof(CareLinkConnectController.Confirm))]
    [InlineData(nameof(CareLinkConnectController.DesktopToken))]
    public async Task CareLinkSignIn_ForbidsADemoSubjectBeforeTheActionRuns(string action)
    {
        var context = BuildContext(SeedSubject(isDemoSubject: true));
        var filters = typeof(CareLinkConnectController).GetCustomAttributes(inherit: true)
            .Concat(typeof(CareLinkConnectController).GetMethod(action)!.GetCustomAttributes(inherit: true))
            .OfType<IAsyncAuthorizationFilter>();

        foreach (var filter in filters)
            await filter.OnAuthorizationAsync(context);

        context.Result.Should().BeOfType<ForbidResult>();
    }

    private Guid SeedSubject(bool isDemoSubject)
    {
        using var db = _db.CreateContext();
        var subject = new SubjectEntity
        {
            Id = Guid.CreateVersion7(),
            Name = isDemoSubject ? "Demo Visitor" : "Real Person",
            IsActive = true,
            IsDemoSubject = isDemoSubject,
        };
        db.Subjects.Add(subject);
        db.SaveChanges();
        return subject.Id;
    }

    private AuthorizationFilterContext BuildContext(Guid? subjectId)
    {
        var dbFactory = new Mock<IDbContextFactory<NocturneDbContext>>();
        dbFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _db.CreateContext());

        var services = new ServiceCollection();
        services.AddSingleton(dbFactory.Object.AsNocturneFactory());
        services.AddSingleton<ISubjectRepository>(new SubjectRepository(dbFactory.Object.AsNocturneFactory(), AccountLinkRoutes.Off, time: TimeProvider.System));

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
        };

        if (subjectId is not null)
        {
            httpContext.Items["AuthContext"] = new AuthContext
            {
                IsAuthenticated = true,
                SubjectId = subjectId,
            };
        }

        return new AuthorizationFilterContext(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            []);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }
}
