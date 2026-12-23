using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Services.Auth;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using Nocturne.Infrastructure.Data.Repositories;

using Nocturne.API.Services.Identity;

namespace Nocturne.API.Tests.Extensions;

/// <summary>
/// Which host the ceremony guard judges, over a real <see cref="PasskeyService"/>.
/// </summary>
public class PasskeyCeremonyHostExtensionsTests
{
    private sealed class StubController : ControllerBase;

    private static StubController ControllerOn(HostString host)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Host = host;

        return new StubController
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private static PasskeyService ServiceFor(string rpId)
    {
        var contexts = TestDbContextFactory.CreateInMemoryContext().AsFactory();
        return new PasskeyService(
            new PasskeyCredentialRepository(contexts), new SpentPasskeyChallenges(), new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System), new TenantMemberService(new TenantMembershipRepository(contexts, AccountLinkRoutes.Off), TimeProvider.System),
            new EphemeralDataProtectionProvider(),
            PasskeyServiceTests.RelyingParty(rpId),
            NullLogger<PasskeyService>.Instance,
            Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Production"), TimeProvider.System);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PortBearingHost_IsAdmitted()
    {
        // The rp.id is a bare host, so the port has to come off before the comparison. An edge
        // published on a non-default port would otherwise refuse every ceremony it serves.
        var controller = ControllerOn(new HostString("cgm.example.com", 8443));

        controller.PasskeyHostRefusal(ServiceFor("cgm.example.com")).Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HostElsewhere_IsRefused()
    {
        var controller = ControllerOn(new HostString("cgm.example.com", 8443));

        var service = ServiceFor("other.example.com");

        controller.PasskeyHostRefusal(service).ShouldWriteBody($$"""
            {
              "title": "Bad Request",
              "status": 400,
              "detail": {{System.Text.Json.JsonSerializer.Serialize(service.DescribeRpIdMismatch("cgm.example.com"))}}
            }
            """);
    }
}
