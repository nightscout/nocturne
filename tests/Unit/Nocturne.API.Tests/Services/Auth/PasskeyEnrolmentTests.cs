using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// The order every passkey enrolment runs in, and what it undoes for each standing its join answers
/// with. No HTTP: the cookies are a recording delivery.
/// </summary>
[Trait("Category", "Unit")]
public class PasskeyEnrolmentTests
{
    private const string Removed = "account removed";
    private const string PasskeyRemoved = "passkey removed";
    private const string Withdrawn = "cookies withdrawn";

    private static readonly Guid Tenant = Guid.NewGuid();

    private readonly Mock<IPasskeyService> _passkeys = new();
    private readonly Mock<IPasskeyCredentialRepository> _credentials = new();
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Mock<ITenantMemberService> _members = new();
    private readonly Mock<ITotpService> _totp = new();
    private readonly Mock<ISessionService> _sessions = new();
    private readonly Mock<IRecoveryCodeService> _codes = new();
    private readonly Mock<IAuthAuditService> _audit = new();
    private readonly ListLogger<PasskeyEnrolment> _log = new();
    private readonly List<string> _steps = [];
    private readonly RecordingDelivery _delivery;

    private readonly Guid _subjectId = Guid.NewGuid();
    private readonly Guid _credentialId = Guid.NewGuid();
    private readonly EnrolmentMatch _match = new EnrolmentMatch.Invite("sam");
    private bool _stillAnEnrolment = true;

    public PasskeyEnrolmentTests()
    {
        _delivery = new RecordingDelivery(_steps);
        _passkeys.Setup(p => p.CompleteRegistrationAsync(
                "attestation", "challenge", It.IsAny<PasskeyRegistrationFlow>(), It.IsAny<Guid>(), _subjectId, It.IsAny<string?>()))
            .Callback(() => _steps.Add("store"))
            .ReturnsAsync(new PasskeyCredentialResult(_credentialId, _subjectId));
        _credentials.Setup(c => c.RemoveAsync(_credentialId, _subjectId, CancellationToken.None))
            .Callback(() => _steps.Add(PasskeyRemoved))
            .ReturnsAsync(true);
        _subjects.Setup(s => s.DeleteAbandonedEnrolmentAsync(_subjectId, _match, _credentialId, CancellationToken.None))
            .ReturnsAsync(() =>
            {
                if (_stillAnEnrolment)
                    _steps.Add(Removed);
                return _stillAnEnrolment;
            });
        _members.Setup(m => m.IsMemberAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _totp.Setup(t => t.GetSecondFactorRequirementAsync(It.IsAny<Guid>(), It.IsAny<string?>()))
            .ReturnsAsync(SecondFactorRequirement.NotEnrolled);
        _totp.Setup(t => t.CreateStepUpTokenAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<bool>())).ReturnsAsync("step-up");
        _sessions.Setup(s => s.IssueSessionAsync(_subjectId, It.IsAny<SessionContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => _steps.Add("session"))
            .ReturnsAsync(new SessionTokenPair("access", "refresh", 900, _subjectId));
        _codes.Setup(c => c.GenerateFirstCodesAsync(_subjectId))
            .Callback(() => _steps.Add("codes"))
            .ReturnsAsync(["code-1"]);
    }

    private PasskeyEnrolment Enrolment() =>
        new(
            _passkeys.Object, _credentials.Object, _subjects.Object, _members.Object,
            new SignInCompletion(
                _totp.Object, _members.Object, _sessions.Object,
                new Mock<ISubjectService>().FindsLocalAccounts().Object, _audit.Object),
            _codes.Object, _audit.Object, _log);

    private PasskeyCeremony Ceremony(Func<Task>? notStored = null, bool showsCodesWhenACodeIsOwed = true) =>
        new(
            new EnrollingSubject(_subjectId, "challenge", PasskeyRegistrationFlow.MemberInvite),
            "attestation",
            Tenant,
            new EnrolmentSignIn(
                SignInEnrolment.Invite, new SessionContext(DeviceDescription: "Invite Passkey"), null, _delivery,
                showsCodesWhenACodeIsOwed),
            notStored,
            new EnrolmentRemoval(_match, "rollback"));

    private Task<EnrolmentOutcome<string>> CompleteAsync(
        EnrolmentStanding standing, Exception? failure = null, PasskeyCeremony? ceremony = null) =>
        Enrolment().CompleteAsync<string>(ceremony ?? Ceremony(), _ =>
        {
            _steps.Add("join");
            return Task.FromResult(new EnrolmentJoin<string>(standing, "answer", failure));
        });

    private static EnrolmentStanding Standing(string name) => name switch
    {
        nameof(EnrolmentStanding.Member) => new EnrolmentStanding.Member(Tenant),
        nameof(EnrolmentStanding.Requested) => new EnrolmentStanding.Requested(),
        nameof(EnrolmentStanding.Unrequested) => new EnrolmentStanding.Unrequested(),
        nameof(EnrolmentStanding.Refused) => new EnrolmentStanding.Refused(),
        nameof(EnrolmentStanding.WithoutTenant) => new EnrolmentStanding.WithoutTenant(),
        nameof(EnrolmentStanding.Unknown) => new EnrolmentStanding.Unknown(),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    private void FailAt(string step, Exception failure)
    {
        switch (step)
        {
            case "session":
                _sessions.Setup(s => s.IssueSessionAsync(_subjectId, It.IsAny<SessionContext>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(failure);
                break;
            case "codes":
                _codes.Setup(c => c.GenerateFirstCodesAsync(_subjectId)).ThrowsAsync(failure);
                break;
            case "cookies":
                _delivery.Failure = failure;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(step), step, null);
        }
    }

    [Theory]
    [InlineData(nameof(EnrolmentStanding.Member))]
    [InlineData(nameof(EnrolmentStanding.WithoutTenant))]
    public async Task The_passkey_is_stored_then_the_join_then_the_session_then_the_codes_then_the_cookies(string standing)
    {
        var outcome = await CompleteAsync(Standing(standing));

        var completed = outcome.Should().BeOfType<EnrolmentOutcome<string>.Completed>().Subject;
        completed.Answer.Should().Be("answer");
        completed.Codes.Should().Equal("code-1");
        completed.SignIn.Should().BeOfType<SignInOutcome.SignedIn>();
        _steps.Should().Equal("store", "join", "session", "codes", "cookies");
    }

    [Fact]
    public async Task A_member_is_checked_for_the_membership_and_a_person_without_a_tenant_is_not()
    {
        _members.Setup(m => m.IsMemberAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var member = await CompleteAsync(new EnrolmentStanding.Member(Tenant));
        var withoutTenant = await CompleteAsync(new EnrolmentStanding.WithoutTenant());

        var refused = member.Should().BeOfType<EnrolmentOutcome<string>.Completed>().Subject;
        refused.SignIn.Should().BeOfType<SignInOutcome.Refused>();
        refused.Codes.Should().BeEmpty();
        withoutTenant.Should().BeOfType<EnrolmentOutcome<string>.Completed>()
            .Which.SignIn.Should().BeOfType<SignInOutcome.SignedIn>();
        _steps.Should().NotContain(new[] { Removed, PasskeyRemoved });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_code_still_owed_makes_recovery_codes_only_for_a_flow_that_shows_them(bool shows)
    {
        _totp.Setup(t => t.GetSecondFactorRequirementAsync(_subjectId, It.IsAny<string?>()))
            .ReturnsAsync(SecondFactorRequirement.CodeRequired);

        var outcome = await CompleteAsync(
            new EnrolmentStanding.Member(Tenant), ceremony: Ceremony(showsCodesWhenACodeIsOwed: shows));

        var completed = outcome.Should().BeOfType<EnrolmentOutcome<string>.Completed>().Subject;
        completed.SignIn.Should().BeOfType<SignInOutcome.SecondFactorRequired>();
        completed.Codes.Should().HaveCount(shows ? 1 : 0);
        _codes.Verify(c => c.GenerateFirstCodesAsync(_subjectId), shows ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task A_stored_request_keeps_the_passkey_and_signs_no_one_in()
    {
        (await CompleteAsync(new EnrolmentStanding.Requested()))
            .Should().Be(new EnrolmentOutcome<string>.Waiting("answer"));

        _steps.Should().Equal("store", "join");
    }

    [Theory]
    [InlineData(nameof(EnrolmentStanding.Unrequested), true, PasskeyRemoved)]
    [InlineData(nameof(EnrolmentStanding.Refused), true, Removed)]
    [InlineData(nameof(EnrolmentStanding.Refused), false, PasskeyRemoved)]
    public async Task A_join_that_took_no_one_is_undone_and_signs_no_one_in(
        string standing, bool stillAnEnrolment, string undone)
    {
        _stillAnEnrolment = stillAnEnrolment;

        (await CompleteAsync(Standing(standing))).Should().Be(new EnrolmentOutcome<string>.NotJoined("answer"));

        _steps.Should().Equal("store", "join", undone);
        VerifyRemovalRow(undone == Removed);
    }

    [Theory]
    [InlineData(nameof(EnrolmentStanding.Member), true, null)]
    [InlineData(nameof(EnrolmentStanding.Requested), true, null)]
    [InlineData(nameof(EnrolmentStanding.Unrequested), true, PasskeyRemoved)]
    [InlineData(nameof(EnrolmentStanding.Unknown), true, Removed)]
    [InlineData(nameof(EnrolmentStanding.Unknown), false, null)]
    public async Task A_join_that_failed_is_undone_by_its_standing_and_its_own_exception_is_rethrown(
        string standing, bool stillAnEnrolment, string? undone)
    {
        _stillAnEnrolment = stillAnEnrolment;
        var failure = Thrown(new DbUpdateException("down"));

        var act = () => CompleteAsync(Standing(standing), failure);

        var thrown = (await act.Should().ThrowAsync<DbUpdateException>()).Which;
        thrown.Should().BeSameAs(failure);
        thrown.StackTrace.Should().Contain(nameof(Thrown), "the place the join failed at is what the log needs");
        string[] expected = undone is null ? ["store", "join"] : ["store", "join", undone];
        _steps.Should().Equal(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_exception_the_join_does_not_answer_with_passes_through_with_nothing_undone(bool isStoreFailure)
    {
        Exception failure = isStoreFailure
            ? new DbUpdateException("down")
            : new InvalidOperationException("a defect in the join");

        var act = () => Enrolment().CompleteAsync<string>(Ceremony(), _ => throw failure);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        _steps.Should().Equal("store");
    }

    [Fact]
    public async Task An_undo_that_fails_while_a_failure_is_handled_is_logged_and_the_first_failure_is_rethrown()
    {
        var failure = new DbUpdateException("the join");
        var undoFailure = new DbUpdateException("the undo");
        _credentials.Setup(c => c.RemoveAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(undoFailure);

        var act = () => CompleteAsync(new EnrolmentStanding.Unrequested(), failure);

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(failure);
        _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception == undoFailure);
    }

    [Theory]
    [InlineData(nameof(EnrolmentStanding.Refused))]
    [InlineData(nameof(EnrolmentStanding.Unknown))]
    public async Task A_failed_join_whose_ceremony_names_no_removal_is_logged_and_its_failure_is_rethrown(string standing)
    {
        var failure = new DbUpdateException("the join");

        var act = () => CompleteAsync(Standing(standing), failure, Ceremony() with { Removal = null });

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(failure);
        _log.Errors.Should().ContainSingle().Which.Should().Contain("names no removal");
        _steps.Should().Equal("store", "join");
    }

    [Fact]
    public async Task A_failed_sign_in_without_a_tenant_whose_ceremony_names_no_removal_is_logged_and_its_failure_is_rethrown()
    {
        var defect = new InvalidOperationException("a defect in the sign-in");
        FailAt("codes", defect);

        var act = () => CompleteAsync(new EnrolmentStanding.WithoutTenant(), ceremony: Ceremony() with { Removal = null });

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
        _log.Errors.Should().ContainSingle().Which.Should().Contain("names no removal");
        _steps.Should().Equal("store", "join", "session", Withdrawn);
    }

    [Fact]
    public async Task An_undo_that_fails_after_a_refused_join_is_the_failure()
    {
        var undoFailure = new DbUpdateException("the undo");
        _subjects.Setup(s => s.DeleteAbandonedEnrolmentAsync(
                It.IsAny<Guid>(), It.IsAny<EnrolmentMatch>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(undoFailure);

        var act = () => CompleteAsync(new EnrolmentStanding.Refused());

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(undoFailure);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("codes")]
    [InlineData("cookies")]
    public async Task A_member_whose_sign_in_fails_keeps_the_account_and_the_passkey(string step)
    {
        var failure = new DbUpdateException("down");
        FailAt(step, failure);

        var act = () => CompleteAsync(new EnrolmentStanding.Member(Tenant));

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(failure);
        _steps.Should().NotContain(new[] { Removed, PasskeyRemoved, Withdrawn });
        if (step != "cookies")
            _steps.Should().NotContain("cookies");
    }

    [Theory]
    [InlineData("session", true)]
    [InlineData("codes", true)]
    [InlineData("cookies", true)]
    [InlineData("codes", false)]
    public async Task A_person_without_a_tenant_whose_sign_in_the_store_fails_is_undone(string step, bool stillAnEnrolment)
    {
        _stillAnEnrolment = stillAnEnrolment;
        var failure = new DbUpdateException("down");
        FailAt(step, failure);

        (await CompleteAsync(new EnrolmentStanding.WithoutTenant()))
            .Should().Be(new EnrolmentOutcome<string>.Undone("answer", failure));

        _steps.Should().Contain(Withdrawn).And.NotContain(PasskeyRemoved, "a kept account needs its way in");
        _steps.Contains(Removed).Should().Be(stillAnEnrolment);
        VerifyRemovalRow(stillAnEnrolment);
    }

    [Fact]
    public async Task A_person_without_a_tenant_whose_sign_in_hits_a_defect_is_undone_and_the_defect_rethrown()
    {
        var defect = new InvalidOperationException("a defect in the sign-in");
        FailAt("codes", defect);

        var act = () => CompleteAsync(new EnrolmentStanding.WithoutTenant());

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
        _steps.Should().Equal("store", "join", "session", Withdrawn, Removed);
    }

    [Fact]
    public async Task What_was_taken_before_the_ceremony_is_given_back_when_the_passkey_is_refused()
    {
        var refusal = new PasskeyRefusedException("spent");
        StoreThrows(refusal);

        (await CompleteAsync(new EnrolmentStanding.Member(Tenant), ceremony: Ceremony(GiveBack)))
            .Should().Be(new EnrolmentOutcome<string>.NotRegistered(refusal));

        _steps.Should().Equal("given back");
    }

    [Fact]
    public async Task What_was_taken_before_the_ceremony_is_given_back_when_the_store_throws()
    {
        var failure = new DbUpdateException("down");
        StoreThrows(failure);

        var act = () => CompleteAsync(new EnrolmentStanding.Member(Tenant), ceremony: Ceremony(GiveBack));

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(failure);
        _steps.Should().Equal("given back");
    }

    [Fact]
    public async Task A_give_back_that_fails_is_the_failure()
    {
        var giveBackFailure = new DbUpdateException("the give-back");
        StoreThrows(new PasskeyRefusedException("spent"));

        var act = () => CompleteAsync(
            new EnrolmentStanding.Member(Tenant), ceremony: Ceremony(() => Task.FromException(giveBackFailure)));

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(giveBackFailure);
        _steps.Should().BeEmpty();
    }

    [Fact]
    public async Task What_was_taken_before_the_ceremony_is_kept_once_the_passkey_is_stored()
    {
        await CompleteAsync(new EnrolmentStanding.Refused(), ceremony: Ceremony(GiveBack));

        _steps.Should().NotContain("given back");
    }

    [Fact]
    public async Task A_setup_another_completion_claimed_passes_through()
    {
        var taken = new SetupOwnerTakenException();
        StoreThrows(taken);

        var act = () => CompleteAsync(new EnrolmentStanding.Member(Tenant));

        (await act.Should().ThrowAsync<SetupOwnerTakenException>()).Which.Should().BeSameAs(taken);
        _steps.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task Only_the_challenges_own_subject_with_no_way_in_and_no_membership_is_enrolling(
        bool isEnrolling, bool isMemberSomewhere, bool found)
    {
        _passkeys.Setup(p => p.FindRegistrationChallengeSubject("challenge", PasskeyRegistrationFlow.MemberInvite)).Returns(_subjectId);
        _subjects.Setup(s => s.IsEnrollingSubjectAsync(_subjectId, _match, It.IsAny<CancellationToken>())).ReturnsAsync(isEnrolling);
        _members.Setup(m => m.GetTenantIdsForSubjectAsync(_subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(isMemberSomewhere ? new List<Guid> { Tenant } : new List<Guid>());

        var enrolling = await Enrolment().FindEnrollingAsync(
            "challenge", PasskeyRegistrationFlow.MemberInvite, _match, CancellationToken.None);

        enrolling.Should().Be(
            found ? new EnrollingSubject(_subjectId, "challenge", PasskeyRegistrationFlow.MemberInvite) : null);
    }

    private Task GiveBack()
    {
        _steps.Add("given back");
        return Task.CompletedTask;
    }

    private void StoreThrows(Exception failure) =>
        _passkeys.Setup(p => p.CompleteRegistrationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PasskeyRegistrationFlow>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string?>()))
            .ThrowsAsync(failure);

    private void VerifyRemovalRow(bool written) =>
        _audit.Verify(
            a => a.LogAsync(
                AuthAuditEventType.SubjectDeleted, _subjectId, true, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), """{"reason":"rollback"}""", It.IsAny<Guid?>(), It.IsAny<AuthAuditActor?>(), It.IsAny<Guid?>()),
            written ? Times.Once() : Times.Never());

    /// <summary>The exception as a join catches it: thrown once, so it has a stack.</summary>
    private static T Thrown<T>(T exception) where T : Exception
    {
        try
        {
            throw exception;
        }
        catch (T caught)
        {
            return caught;
        }
    }

    private sealed class RecordingDelivery(List<string> steps) : ISignInDelivery
    {
        public Exception? Failure { get; set; }

        public Task DeliverAsync(SignInOutcome outcome)
        {
            steps.Add("cookies");
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }

        public void Withdraw() => steps.Add(Withdrawn);
    }
}
