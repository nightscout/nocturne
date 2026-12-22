using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.TestDoubles;

internal static class PasskeyEnrolments
{
    /// <summary>For a controller under test in an action that enrols no one: every step answers as a bare mock does.</summary>
    public static PasskeyEnrolment NotReached() =>
        new(
            Mock.Of<IPasskeyService>(),
            Mock.Of<IPasskeyCredentialRepository>(),
            Mock.Of<ISubjectRepository>(),
            Mock.Of<ITenantMemberService>(),
            new SignInCompletion(
                Mock.Of<ITotpService>(), Mock.Of<ITenantMemberService>(), Mock.Of<ISessionService>(),
                Mock.Of<ISubjectService>(), Mock.Of<IAuthAuditService>()),
            Mock.Of<IRecoveryCodeService>(),
            Mock.Of<IAuthAuditService>(),
            NullLogger<PasskeyEnrolment>.Instance);
}
