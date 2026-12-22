using System.Runtime.ExceptionServices;
using System.Text.Json;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Enrols a person with a first passkey: the access request, the member invite, the tenant creation
/// link and first-run setup. It stores the passkey, runs the flow's join, signs the person in
/// through <see cref="SignInCompletion"/>, makes their first recovery codes and has the cookies
/// written, in that order, and undoes what it stored when the join did not take them.
/// </summary>
/// <remarks>
/// The undo follows from the <see cref="EnrolmentStanding"/> the join answers with, never from the
/// flow:
/// <list type="bullet">
/// <item><description><see cref="EnrolmentStanding.Member"/> and <see cref="EnrolmentStanding.Requested"/>:
/// nothing, whatever fails next. The passkey is the person's way in.</description></item>
/// <item><description><see cref="EnrolmentStanding.Unrequested"/>: the passkey.</description></item>
/// <item><description><see cref="EnrolmentStanding.Refused"/>: the account, or the passkey alone when the
/// account is no longer an enrolment.</description></item>
/// <item><description><see cref="EnrolmentStanding.Unknown"/>, and <see cref="EnrolmentStanding.WithoutTenant"/>
/// when a step after the join throws: the account, or nothing when it is no longer an enrolment.</description></item>
/// </list>
/// An exception the join throws, rather than answers with, passes through with nothing undone.
/// </remarks>
public sealed class PasskeyEnrolment
{
    private readonly IPasskeyService _passkeys;
    private readonly IPasskeyCredentialRepository _credentials;
    private readonly ISubjectRepository _subjects;
    private readonly ITenantMemberService _members;
    private readonly SignInCompletion _signIn;
    private readonly IRecoveryCodeService _recoveryCodes;
    private readonly IAuthAuditService _audit;
    private readonly ILogger<PasskeyEnrolment> _logger;

    public PasskeyEnrolment(
        IPasskeyService passkeys,
        IPasskeyCredentialRepository credentials,
        ISubjectRepository subjects,
        ITenantMemberService members,
        SignInCompletion signIn,
        IRecoveryCodeService recoveryCodes,
        IAuthAuditService audit,
        ILogger<PasskeyEnrolment> logger)
    {
        _passkeys = passkeys;
        _credentials = credentials;
        _subjects = subjects;
        _members = members;
        _signIn = signIn;
        _recoveryCodes = recoveryCodes;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>Creates the subject an anonymous enrolment is for and mints its registration challenge.</summary>
    /// <remarks>Each start creates its own subject and never resumes one (<see cref="FindEnrollingAsync"/>).</remarks>
    public async Task<StartedEnrolment> BeginAsync(
        NewSubject subject, string username, PasskeyRegistrationFlow flow, CancellationToken ct)
    {
        var subjectId = await _subjects.CreateAsync(subject with { Username = username }, ct);
        return new StartedEnrolment(
            subjectId, await _passkeys.GenerateRegistrationOptionsAsync(subjectId, username, flow));
    }

    /// <summary>
    /// The subject the registration challenge <paramref name="challengeToken"/> was issued for by
    /// <paramref name="flow"/>'s options step, while it is still what that step left for
    /// <paramref name="match"/> (<see cref="ISubjectRepository.IsEnrollingSubjectAsync"/>) with no
    /// membership in any tenant, or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Each options step creates its own subject and never resumes one, so the challenge it returned
    /// is the only thing that names that subject.
    /// <para>
    /// A subject holding membership anywhere is somebody's account, not an anonymous enrolment.
    /// Subjects are global and passkeys are stored against the subject, so the membership check is
    /// not scoped to the current tenant. It is asked through <see cref="ITenantMemberService"/>,
    /// whose enumeration is pinned to that subject (<c>app.current_subject_id</c>) and so reads only
    /// that subject's memberships.
    /// </para>
    /// </remarks>
    public async Task<EnrollingSubject?> FindEnrollingAsync(
        string challengeToken, PasskeyRegistrationFlow flow, EnrolmentMatch match, CancellationToken ct)
    {
        if (_passkeys.FindRegistrationChallengeSubject(challengeToken, flow) is not { } subjectId
            || !await _subjects.IsEnrollingSubjectAsync(subjectId, match, ct))
        {
            return null;
        }

        var memberships = await _members.GetTenantIdsForSubjectAsync(subjectId);
        return memberships.Count == 0 ? new EnrollingSubject(subjectId, challengeToken, flow) : null;
    }

    /// <summary>
    /// Completes <paramref name="ceremony"/>: stores the passkey, runs <paramref name="join"/> with it,
    /// and signs the person in when the join leaves them someone who can be.
    /// </summary>
    /// <remarks>
    /// Takes no cancellation token: once the passkey is stored, a visitor who disconnects must not stop
    /// the join or the undo halfway.
    /// </remarks>
    /// <exception cref="SetupOwnerTakenException">
    /// From <see cref="IPasskeyService.CompleteRegistrationAsync"/>, for the setup flow.
    /// </exception>
    public async Task<EnrolmentOutcome<T>> CompleteAsync<T>(
        PasskeyCeremony ceremony, Func<PasskeyCredentialResult, Task<EnrolmentJoin<T>>> join)
    {
        var (stored, refusal) = await StoreAsync(ceremony);
        if (stored is null)
            return new EnrolmentOutcome<T>.NotRegistered(refusal!);

        var joined = await join(stored);

        if (joined.Failure is { } failure)
        {
            await TryUndoAsync(ceremony, stored, joined.Standing);
            ExceptionDispatchInfo.Throw(failure);
        }

        switch (joined.Standing)
        {
            case EnrolmentStanding.Requested:
                return new EnrolmentOutcome<T>.Waiting(joined.Answer);

            case EnrolmentStanding.Unrequested or EnrolmentStanding.Refused:
                await UndoAsync(ceremony, stored, joined.Standing);
                return new EnrolmentOutcome<T>.NotJoined(joined.Answer);

            case EnrolmentStanding.Member member:
                return await SignInAsync(ceremony, stored, joined.Answer, new SignInAdmission.Member(member.TenantId));

            case EnrolmentStanding.WithoutTenant:
                try
                {
                    return await SignInAsync(ceremony, stored, joined.Answer, new SignInAdmission.Account());
                }
                catch (Exception ex) when (ceremony.SignIn is not null)
                {
                    // The account is a member nowhere and never got its session, so any failure here,
                    // not only the store's, leaves one that could never sign in.
                    ceremony.SignIn.Delivery.Withdraw();
                    await TryUndoAsync(ceremony, stored, joined.Standing);
                    if (!StoreFailure.Is(ex))
                        throw;

                    return new EnrolmentOutcome<T>.Undone(joined.Answer, ex);
                }

            default:
                throw new InvalidOperationException(
                    $"A join that did not fail cannot answer {joined.Standing.GetType().Name}.");
        }
    }

    private async Task<(PasskeyCredentialResult? Stored, Exception? Refusal)> StoreAsync(PasskeyCeremony ceremony)
    {
        PasskeyCredentialResult? stored = null;
        try
        {
            stored = await _passkeys.CompleteRegistrationAsync(
                ceremony.AttestationResponseJson, ceremony.Subject.ChallengeToken, ceremony.Subject.Flow,
                ceremony.TenantId, expectedSubjectId: ceremony.Subject.SubjectId);
            return (stored, null);
        }
        catch (Exception ex) when (IsRegistrationRefusal(ex))
        {
            return (null, ex);
        }
        finally
        {
            if (stored is null && ceremony.NotStored is { } giveBack)
                await giveBack();
        }
    }

    /// <summary>
    /// The refusals <see cref="IPasskeyService.CompleteRegistrationAsync"/> names. A
    /// <see cref="JsonException"/> is a body that is not an attestation. Anything else is not a refusal
    /// and is left to the error handler.
    /// </summary>
    public static bool IsRegistrationRefusal(Exception ex) =>
        ex is PasskeyRefusedException or JsonException;

    /// <summary>
    /// The sign-in that ends an enrolment: the outcome, the person's first recovery codes
    /// (<see cref="IRecoveryCodeService.GenerateFirstCodesAsync"/>), then the cookies.
    /// </summary>
    /// <remarks>
    /// The codes are made before the cookies are written, so codes that cannot be made leave no session
    /// cookie and the next passkey sign-in makes them. The cost is a failure while the cookies are
    /// written: the person then holds codes they never saw, the next sign-in shows none, and they make
    /// a new set once signed in. A subject the enrolment just made holds no codes, so the first set is
    /// always issued.
    /// </remarks>
    private async Task<EnrolmentOutcome<T>> SignInAsync<T>(
        PasskeyCeremony ceremony, PasskeyCredentialResult stored, T? answer, SignInAdmission admission)
    {
        var request = ceremony.SignIn
            ?? throw new InvalidOperationException("An enrolment that admits the person names its sign-in.");

        var outcome = await _signIn.CompleteAsync(new SignInAttempt(
            stored.SubjectId,
            SignInMethod.Passkey,
            admission,
            new SecondFactorProof.Primary(request.TrustedDeviceToken),
            request.Session,
            Enrolment: request.Enrolment));

        var showsCodes = outcome switch
        {
            SignInOutcome.SignedIn => true,
            SignInOutcome.SecondFactorRequired => request.ShowsCodesWhenACodeIsOwed,
            SignInOutcome.Refused => false,
            _ => throw new InvalidOperationException($"Unknown sign-in outcome {outcome.GetType().Name}."),
        };
        List<string> codes = showsCodes
            ? await _recoveryCodes.GenerateFirstCodesAsync(stored.SubjectId) ?? []
            : [];

        await request.Delivery.DeliverAsync(outcome);

        return new EnrolmentOutcome<T>.Completed(answer, outcome, codes);
    }

    /// <summary>
    /// <see cref="UndoAsync"/> for an enrolment that is already failing: a store failure of the undo, or a
    /// ceremony that names no removal, is logged, so it cannot replace the failure being handled.
    /// </summary>
    private async Task TryUndoAsync(PasskeyCeremony ceremony, PasskeyCredentialResult stored, EnrolmentStanding standing)
    {
        if (ceremony.Removal is null
            && standing is EnrolmentStanding.Refused or EnrolmentStanding.Unknown or EnrolmentStanding.WithoutTenant)
        {
            _logger.LogError(
                "Enrolment: the ceremony names no removal, so subject {SubjectId} was kept", stored.SubjectId);
            return;
        }

        try
        {
            await UndoAsync(ceremony, stored, standing);
        }
        catch (Exception undoFailure) when (StoreFailure.Is(undoFailure))
        {
            _logger.LogError(undoFailure, "Enrolment: the rollback of an abandoned account failed");
        }
    }

    private async Task UndoAsync(PasskeyCeremony ceremony, PasskeyCredentialResult stored, EnrolmentStanding standing)
    {
        switch (standing)
        {
            case EnrolmentStanding.Member or EnrolmentStanding.Requested:
                break;
            case EnrolmentStanding.Unrequested:
                await RemovePasskeyAsync(stored);
                break;
            case EnrolmentStanding.Refused:
                if (!await TryRemoveAccountAsync(ceremony, stored))
                    await RemovePasskeyAsync(stored);
                break;
            case EnrolmentStanding.Unknown or EnrolmentStanding.WithoutTenant:
                await TryRemoveAccountAsync(ceremony, stored);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(standing), standing, null);
        }
    }

    private Task RemovePasskeyAsync(PasskeyCredentialResult stored) =>
        _credentials.RemoveAsync(stored.CredentialId, stored.SubjectId, CancellationToken.None);

    /// <summary>
    /// Removes the account the enrolment made, so the link and the username can be used again. False,
    /// with the account kept, when it is no longer an enrolment because it joined someone meanwhile.
    /// </summary>
    private async Task<bool> TryRemoveAccountAsync(PasskeyCeremony ceremony, PasskeyCredentialResult stored)
    {
        var (match, reason) = ceremony.Removal
            ?? throw new InvalidOperationException("An enrolment whose account can be removed names its removal.");

        if (await _subjects.DeleteAbandonedEnrolmentAsync(
                stored.SubjectId, match, stored.CredentialId, CancellationToken.None))
        {
            await _audit.LogAsync(AuthAuditEventType.SubjectDeleted, stored.SubjectId, success: true,
                detailsJson: JsonSerializer.Serialize(new { reason }));
            return true;
        }

        _logger.LogWarning(
            "Enrolment: subject {SubjectId} was no longer an enrolment, so it was kept", stored.SubjectId);
        return false;
    }
}

/// <summary>A started enrolment: the subject made for it and the options the browser needs.</summary>
public sealed record StartedEnrolment(Guid SubjectId, PasskeyRegistrationOptions Options);

/// <summary>The subject a passkey is being registered for, and the challenge issued for it.</summary>
/// <param name="SubjectId">Resolved by the server, never taken from the request.</param>
/// <param name="ChallengeToken">The challenge the ceremony answers.</param>
/// <param name="Flow">The flow the challenge must have been minted for.</param>
public sealed record EnrollingSubject(
    Guid SubjectId, string ChallengeToken, PasskeyRegistrationFlow Flow);

/// <summary>What removing the account an enrolment made needs.</summary>
/// <param name="Match">What the options step left, checked again before the account is removed.</param>
/// <param name="Reason">The reason the audit row gives. It decides nothing.</param>
public sealed record EnrolmentRemoval(EnrolmentMatch Match, string Reason);

/// <summary>What the complete step of an enrolment hands over.</summary>
/// <param name="Subject">Who enrols.</param>
/// <param name="AttestationResponseJson">The browser's answer to the challenge.</param>
/// <param name="TenantId">The tenant the ceremony runs on; empty when it runs on none.</param>
/// <param name="SignIn">The sign-in that ends the enrolment; null for one that signs no one in.</param>
/// <param name="NotStored">Gives back what the flow took before the ceremony. Runs only when no passkey
/// was stored, whether the ceremony was refused or threw.</param>
/// <param name="Removal">Null for a flow whose join never answers <see cref="EnrolmentStanding.Refused"/>,
/// <see cref="EnrolmentStanding.Unknown"/> or <see cref="EnrolmentStanding.WithoutTenant"/>.</param>
public sealed record PasskeyCeremony(
    EnrollingSubject Subject,
    string AttestationResponseJson,
    Guid TenantId,
    EnrolmentSignIn? SignIn = null,
    Func<Task>? NotStored = null,
    EnrolmentRemoval? Removal = null);

/// <summary>The sign-in an enrolment ends with.</summary>
/// <param name="Enrolment">The enrolment the audit rows name.</param>
/// <param name="Session">The session's device description and the request's address and agent.</param>
/// <param name="TrustedDeviceToken">The trusted-device cookie the request carried.</param>
/// <param name="Delivery">Writes the cookies of the outcome.</param>
/// <param name="ShowsCodesWhenACodeIsOwed">
/// Whether the flow's answer shows the recovery codes when an authenticator code is still owed. When it
/// does not, none are made: codes nobody sees would stop the next sign-in from giving any.
/// </param>
public sealed record EnrolmentSignIn(
    SignInEnrolment Enrolment,
    SessionContext Session,
    string? TrustedDeviceToken,
    ISignInDelivery Delivery,
    bool ShowsCodesWhenACodeIsOwed);

/// <summary>Hands the outcome of a sign-in to the person's browser.</summary>
public interface ISignInDelivery
{
    Task DeliverAsync(SignInOutcome outcome);

    /// <summary>Takes back what <see cref="DeliverAsync"/> wrote, because the account is being removed.</summary>
    void Withdraw();
}

/// <summary>What a join answers with.</summary>
/// <param name="Standing">What is now true of the person.</param>
/// <param name="Answer">The flow's own result, handed back in the outcome.</param>
/// <param name="Failure">The exception the join failed with, rethrown as it is once the undo the
/// standing calls for has run; null when it did not fail.</param>
public sealed record EnrolmentJoin<T>(EnrolmentStanding Standing, T? Answer, Exception? Failure = null);

/// <summary>What is true of the person once the join has run. <see cref="PasskeyEnrolment"/> says what each undoes.</summary>
public abstract record EnrolmentStanding
{
    private EnrolmentStanding() { }

    /// <summary>A member of <paramref name="TenantId"/>.</summary>
    public sealed record Member(Guid TenantId) : EnrolmentStanding;

    /// <summary>
    /// A request to join is stored, or may be: an owner who approves it must leave a member who can
    /// sign in, so the passkey stays while nobody knows.
    /// </summary>
    public sealed record Requested : EnrolmentStanding;

    /// <summary>No request to join is stored. The pending account stays, so its options need not be asked again.</summary>
    public sealed record Unrequested : EnrolmentStanding;

    /// <summary>
    /// The join took no one, so the account and its passkey would sign in nowhere.
    /// Needs <see cref="PasskeyCeremony.Removal"/>.
    /// </summary>
    public sealed record Refused : EnrolmentStanding;

    /// <summary>
    /// A member nowhere, signed in all the same because this session is the account's only way in. No
    /// membership is checked for it, so <c>SignInCompletionAllowlistTests</c> pins who builds one.
    /// Needs <see cref="PasskeyCeremony.Removal"/>.
    /// </summary>
    public sealed record WithoutTenant : EnrolmentStanding;

    /// <summary>
    /// The join failed and may have landed: an account that did join keeps its passkey as its way in.
    /// Needs <see cref="PasskeyCeremony.Removal"/>.
    /// </summary>
    public sealed record Unknown : EnrolmentStanding;
}

/// <summary>How an enrolment ended.</summary>
public abstract record EnrolmentOutcome<T>
{
    private EnrolmentOutcome() { }

    /// <summary>The attestation was refused and no passkey was stored.</summary>
    public sealed record NotRegistered(Exception Refusal) : EnrolmentOutcome<T>;

    /// <summary>The join took no one, and what the ceremony stored is undone.</summary>
    public sealed record NotJoined(T? Answer) : EnrolmentOutcome<T>;

    /// <summary>A request to join is stored and waits for an owner. No one is signed in.</summary>
    public sealed record Waiting(T? Answer) : EnrolmentOutcome<T>;

    /// <summary>The sign-in ran, whatever its outcome. <paramref name="Codes"/> are the first recovery codes, if any were made.</summary>
    public sealed record Completed(T? Answer, SignInOutcome SignIn, List<string> Codes) : EnrolmentOutcome<T>;

    /// <summary>The store failed while an account without a tenant was signed in, and the account is undone.</summary>
    public sealed record Undone(T? Answer, Exception Failure) : EnrolmentOutcome<T>;
}
