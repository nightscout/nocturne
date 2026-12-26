using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// A live session whose grant was revoked after the request authenticated with it, so
/// <see cref="Nocturne.API.Extensions.HttpContextExtensions.CredentialMakerAsync"/> refuses it.
/// </summary>
internal static class RevokedPresentedGrant
{
    public static void PresentRevokedGrant(this HttpContext http, Guid subjectId)
    {
        var tenantId = Guid.CreateVersion7();
        var grantId = Guid.CreateVersion7();
        var grants = new Mock<IOAuthGrantRepository>();
        grants
            .Setup(g => g.GetStateAsync(tenantId, grantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthGrantState(DateTime.UtcNow, null, [Scope.FullAccess], false, null));
        var sessions = new Mock<IFirstPartyTokenRepository>();
        sessions
            .Setup(s => s.HasLiveSessionAsync(subjectId, "session", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(s => s.IsDemoSubjectAsync(subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        http.RequestServices = new ServiceCollection()
            .AddSingleton(subjects.Object)
            .AddSingleton(grants.Object)
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new CallerSessionLiveness(sessions.Object, TimeProvider.System))
            .BuildServiceProvider();
        http.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = subjectId,
            TenantId = tenantId,
            TokenId = grantId,
            SessionId = "session",
        };
    }
}
