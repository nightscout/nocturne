using System.Text.Json;
using FluentAssertions;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Subject = Nocturne.Core.Models.Authorization.Subject;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A remote account (<see cref="SubjectKind.Remote"/>) signs in on its home server. Whatever a local
/// method proved, the one place a sign-in completes refuses it, and the one place a session is
/// issued does not issue one.
/// </summary>
[Trait("Category", "Unit")]
public class RemoteAccountSignInTests
{
    private readonly Mock<ITotpService> _totp = new(MockBehavior.Strict);
    private readonly Mock<ITenantMemberService> _members = new(MockBehavior.Strict);
    private readonly Mock<ISessionService> _sessions = new(MockBehavior.Strict);
    private readonly Mock<ISubjectService> _subjects = new();
    private readonly Mock<IAuthAuditService> _audit = new();
    private static readonly SignInFactor Passkey = new SignInFactor.Passkey(Guid.CreateVersion7());
    private readonly Guid _subjectId = Guid.CreateVersion7();

    public RemoteAccountSignInTests() =>
        _subjects.Setup(s => s.GetSubjectByIdAsync(_subjectId))
            .ReturnsAsync(new Subject { Id = _subjectId, Name = "Follower", Kind = SubjectKind.Remote });

    public static TheoryData<SignInMethod, SignInAdmission, SecondFactorProof, SignInEnrolment?> Attempts
    {
        get
        {
            var primary = new SecondFactorProof.Primary(TrustedDeviceToken: "trusted");
            var tenant = Guid.CreateVersion7();
            return new()
            {
                { SignInMethod.Passkey, new SignInAdmission.Member(tenant), primary, null },
                { SignInMethod.Oidc, new SignInAdmission.Member(tenant), primary, null },
                { SignInMethod.Oidc, new SignInAdmission.Account(), primary, null },
                { SignInMethod.Totp, new SignInAdmission.Member(tenant), new SecondFactorProof.CodeVerified(new TotpLoginResult(Guid.Empty, "follower", "Follower", tenant, false, Passkey, Guid.CreateVersion7())), null },
                { SignInMethod.Passkey, new SignInAdmission.Invite(tenant), primary, SignInEnrolment.Invite },
                { SignInMethod.Passkey, new SignInAdmission.Account(), primary, SignInEnrolment.TenantInvite },
                { SignInMethod.Passkey, new SignInAdmission.Member(tenant), primary, SignInEnrolment.Setup },
            };
        }
    }

    /// <summary>
    /// The mocks are strict: a refusal that asked admission, the gate or the session service
    /// anything would throw.
    /// </summary>
    [Theory]
    [MemberData(nameof(Attempts))]
    public async Task EveryMethod_RefusesARemoteAccount_BeforeAdmissionTheGateAndTheSession(
        SignInMethod method, SignInAdmission admission, SecondFactorProof proof, SignInEnrolment? enrolment)
    {
        string? details = null;
        _audit.Setup(a => a.LogAsync(
                AuthAuditEventType.FailedAuth, _subjectId, false, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<AuthAuditActor?>(), It.IsAny<Guid?>()))
            .Callback((string _, Guid? _, bool _, string? _, string? _, string? _, string? json, Guid? _, AuthAuditActor? _, Guid? _) => details = json)
            .Returns(Task.CompletedTask);
        var completion = new SignInCompletion(_totp.Object, _members.Object, _sessions.Object, _subjects.Object, _audit.Object);

        var outcome = await completion.CompleteAsync(new SignInAttempt(
            _subjectId, method, Passkey, admission, proof, new SessionContext(DeviceDescription: "Browser"), Enrolment: enrolment));

        outcome.Should().Be(new SignInOutcome.Refused(SignInRefusal.RemoteAccount));
        JsonDocument.Parse(details!).RootElement.GetProperty("reason").GetString().Should().Be("remote_account");
        _subjects.Verify(s => s.UpdateLastLoginAsync(It.IsAny<Guid>()), Times.Never);
    }

    /// <summary>A subject whose row is not found is not read as an account of this server.</summary>
    [Fact]
    public async Task ASubjectWithNoRow_IsRefusedAsNotFound()
    {
        var missing = Guid.CreateVersion7();
        string? details = null;
        _audit.Setup(a => a.LogAsync(
                AuthAuditEventType.FailedAuth, missing, false, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<AuthAuditActor?>(), It.IsAny<Guid?>()))
            .Callback((string _, Guid? _, bool _, string? _, string? _, string? _, string? json, Guid? _, AuthAuditActor? _, Guid? _) => details = json)
            .Returns(Task.CompletedTask);
        var completion = new SignInCompletion(_totp.Object, _members.Object, _sessions.Object, _subjects.Object, _audit.Object);

        var outcome = await completion.CompleteAsync(new SignInAttempt(
            missing, SignInMethod.Passkey, Passkey, new SignInAdmission.Account(), new SecondFactorProof.Primary(TrustedDeviceToken: null),
            new SessionContext(DeviceDescription: "Browser")));

        outcome.Should().Be(new SignInOutcome.Refused(SignInRefusal.SubjectNotFound));
        JsonDocument.Parse(details!).RootElement.GetProperty("reason").GetString().Should().Be("subject_not_found");
        _subjects.Verify(s => s.UpdateLastLoginAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task IssuingASession_ForARemoteAccount_Throws_AndStoresNoRefreshToken()
    {
        var jwt = new Mock<IJwtService>(MockBehavior.Strict);
        var refreshTokens = new Mock<IRefreshTokenService>(MockBehavior.Strict);
        var service = new SessionService(jwt.Object, _subjects.Object, refreshTokens.Object);

        await FluentActions.Awaiting(() => service.IssueSessionAsync(_subjectId, new SessionContext()))
            .Should().ThrowAsync<RemoteAccountSessionException>();
    }
}
