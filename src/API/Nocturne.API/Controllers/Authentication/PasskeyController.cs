using System.Text.Json;
using Fido2NetLib;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Controllers.Authentication;

/// <summary>
/// Passkey sign-in, registration and recovery. A caller can register a passkey, sign in with one,
/// and sign in with a recovery code. A signed-in caller can list and delete passkeys, create a new
/// set of recovery codes, and read how many recovery codes remain.
/// </summary>
/// <remarks>
/// Implements WebAuthn/FIDO2 ceremonies.
///
/// Authentication flows:
/// <list type="bullet">
///   <item><description><b>Registration</b> (authenticated, enrols onto the caller's own account): <c>POST /register/options</c> → <c>POST /register/complete</c></description></item>
///   <item><description><b>Discoverable login</b> (no username): <c>POST /login/discoverable/options</c> → <c>POST /login/complete</c></description></item>
///   <item><description><b>Non-discoverable login</b> (with username): <c>POST /login/options</c> → <c>POST /login/complete</c></description></item>
///   <item><description><b>Recovery:</b> <c>POST /recovery/verify</c> spends one of the member's own recovery codes for a <see cref="RecoverySession"/>.</description></item>
///   <item><description><b>Recovery mode:</b> <c>POST /recovery-mode/redeem</c> spends a code an administrator or the operator issued, or an emailed recovery link, for the same session.</description></item>
///   <item><description><b>Recovery link:</b> <c>POST /recovery-link</c> asks for a recovery link to be emailed to a confirmed address.</description></item>
///   <item><description><b>Initial setup:</b> handled by the setup controller under <c>/api/v4/setup/</c>, not here.</description></item>
///   <item><description><b>Invite acceptance:</b> <c>POST /invite/options</c> → <c>POST /invite/complete</c> using a pre-issued invite token.</description></item>
/// </list>
///
/// Login hands the proved subject to <see cref="SignInCompletion"/>, which issues the session. The access
/// request, invite acceptance and the tenant creation link go through <see cref="PasskeyEnrolment"/>.
///
/// Passkey deletion is guarded by <see cref="ISubjectService.TryRemovePasskeyCredentialAsync"/> which
/// enforces an atomic last-factor check inside a serializable transaction.
/// </remarks>
/// <seealso cref="IPasskeyService"/>
/// <seealso cref="IJwtService"/>
/// <seealso cref="ISessionService"/>
/// <seealso cref="IRecoveryCodeService"/>
/// <seealso cref="ISubjectService"/>
/// <seealso cref="IAuthAuditService"/>
[ApiController]
[Route("api/auth/passkey")]
[System.ComponentModel.DisplayName("Passkeys")]
[Tags("Authentication")]
[AllowDuringSetup]
public class PasskeyController : ControllerBase
{
    private const string AccessRequestActor = "passkey:access-request";

    private readonly IPasskeyService _passkeyService;
    private readonly SignInCompletion _signIn;
    private readonly PasskeyEnrolment _enrolment;
    private readonly ITrustedDeviceService _trustedDevices;
    private readonly IRecoveryCodeService _recoveryCodeService;
    private readonly RecoverySession _recoverySession;
    private readonly ISubjectService _subjectService;
    private readonly IAuthAuditService _auditService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ITenantService _tenantService;
    private readonly ISubjectRepository _subjects;
    private readonly ITenantRepository _tenants;
    private readonly ITenantMembershipRepository _members;
    private readonly INocturneDbContextFactory _dbContextFactory;
    private readonly OidcOptions _oidcOptions;
    private readonly ILogger<PasskeyController> _logger;
    private readonly TimeProvider _time;

    /// <param name="passkeyService">Generates each ceremony's options, verifies its response, and lists a subject's passkeys.</param>
    /// <param name="signIn">Finishes a passkey login once the ceremony has proved the subject.</param>
    /// <param name="enrolment">Runs the ceremony of an access request, an invite acceptance and a tenant creation.</param>
    /// <param name="trustedDevices">Forgets a subject's trusted devices when a recovery code or link is spent.</param>
    /// <param name="recoveryCodeService">Generates, counts, verifies and voids recovery codes.</param>
    /// <param name="recoverySession">Starts, reads and spends the recovery session a recovery code buys.</param>
    /// <param name="subjectService">Counts a subject's sign-in factors and removes a passkey under the last-factor check.</param>
    /// <param name="auditService">Records the login and recovery outcomes in the auth audit log.</param>
    /// <param name="tenantAccessor">For the id of the request's tenant.</param>
    /// <param name="tenantService">Stored, and read by no action.</param>
    /// <param name="subjects">Reads, creates and updates the subjects the ceremonies enrol or sign in.</param>
    /// <param name="tenants">Reads the request's tenant and marks its onboarding complete.</param>
    /// <param name="members">For the owners an access request is announced to.</param>
    /// <param name="dbContextFactory">For the login codes the ceremonies read beside the subjects.</param>
    /// <param name="oidcOptions">For the cookie settings the session and recovery cookies are written with.</param>
    /// <param name="logger">Logs failed ceremonies and invite enrolments.</param>
    /// <param name="timeProvider">The clock a member's end date is judged by.</param>
    public PasskeyController(
        IPasskeyService passkeyService,
        SignInCompletion signIn,
        PasskeyEnrolment enrolment,
        ITrustedDeviceService trustedDevices,
        IRecoveryCodeService recoveryCodeService,
        RecoverySession recoverySession,
        ISubjectService subjectService,
        IAuthAuditService auditService,
        ITenantAccessor tenantAccessor,
        ITenantService tenantService,
        ISubjectRepository subjects,
        ITenantRepository tenants,
        ITenantMembershipRepository members,
        INocturneDbContextFactory dbContextFactory,
        IOptions<OidcOptions> oidcOptions,
        ILogger<PasskeyController> logger,
        TimeProvider timeProvider)
    {
        _time = timeProvider;
        _passkeyService = passkeyService;
        _signIn = signIn;
        _enrolment = enrolment;
        _trustedDevices = trustedDevices;
        _recoveryCodeService = recoveryCodeService;
        _recoverySession = recoverySession;
        _subjectService = subjectService;
        _auditService = auditService;
        _tenantAccessor = tenantAccessor;
        _tenantService = tenantService;
        _subjects = subjects;
        _tenants = tenants;
        _members = members;
        _dbContextFactory = dbContextFactory;
        _oidcOptions = oidcOptions.Value;
        _logger = logger;
    }

    /// <summary>
    /// Generate registration options for a new passkey credential on the caller's own account. The account comes from the caller's credentials; the request cannot name another.
    /// </summary>
    /// <remarks>
    /// The subject comes from the caller's credentials, never from the request: a caller-supplied
    /// subject id would let anyone enrol their own authenticator onto another account.
    /// </remarks>
    [HttpPost("register/options")]
    [RequireInteractiveSession]
    [DenyDemoSubject]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-register")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<PasskeyOptionsResponse>> RegisterOptions([FromBody] PasskeyRegisterOptionsRequest request)
    {
        if (this.PasskeyHostRefusal(_passkeyService) is { } refusal)
            return refusal;

        if (await ResolveRegistrationSubjectAsync(HttpContext.RequestAborted) is not { } registering)
        {
            return Problem(detail: "Authentication required", statusCode: 401, title: "Unauthorized");
        }

        if (string.IsNullOrEmpty(request.Username))
        {
            return Problem(detail: "Username is required", statusCode: 400, title: "Bad Request");
        }

        var result = await _passkeyService.GenerateRegistrationOptionsAsync(
            registering.SubjectId, request.Username, PasskeyRegistrationFlow.OwnAccount);

        return Ok(new PasskeyOptionsResponse
        {
            Options = result.OptionsJson,
            ChallengeToken = result.ChallengeToken,
        });
    }

    /// <summary>
    /// Resolves which subject a registration ceremony is allowed to bind a credential to.
    /// </summary>
    /// <returns>
    /// The subject to register against and whether the caller is signed in as it, or
    /// <see langword="null"/> when none qualifies.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The request deliberately gets no say in this. The subject id is sealed into the challenge
    /// token here, so honouring a caller-supplied one let an anonymous caller bind their own
    /// authenticator to any subject whose id they knew and then log in as them.
    /// </para>
    /// <para>
    /// Two flows reach these endpoints: adding a passkey to your own account, and enrolling one
    /// under a <see cref="RecoverySession"/>. Every other enrolment has its own endpoint with its
    /// own precondition: the first owner, invite acceptance, an access request, and an account
    /// with no sign-in method left. None of them resolve a subject here, and none redeem a
    /// challenge minted here: each challenge is bound to the flow that minted it
    /// (<see cref="PasskeyRegistrationFlow"/>).
    /// </para>
    /// <para>
    /// A caller whose subject is inactive or whose session has ended is not signed in here
    /// (<see cref="HttpContextExtensions.IsCallerSubjectInactiveAsync"/>): the request is read as
    /// one with no session, so a recovery session it also carries still enrols.
    /// </para>
    /// </remarks>
    private async Task<RegistrationSubject?> ResolveRegistrationSubjectAsync(CancellationToken ct)
    {
        if (HttpContext.GetAuthContext() is { IsAuthenticated: true, SubjectId: { } signedIn }
            && !await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return new RegistrationSubject(signedIn, SignedIn: true);

        return await _recoverySession.ReadSubjectAsync(HttpContext, ct) is { } recovering
            ? new RegistrationSubject(recovering, SignedIn: false)
            : null;
    }

    private readonly record struct RegistrationSubject(Guid SubjectId, bool SignedIn);

    /// <summary>
    /// Complete passkey registration with attestation response. The challenge must have been issued for the caller's own account. Under a recovery session this is the session's one enrolment: it issues no session, and the caller then signs in with the new passkey.
    /// </summary>
    /// <remarks>
    /// The challenge must have been issued by <see cref="RegisterOptions"/> for the subject the
    /// caller's credentials resolve to (<see cref="PasskeyRegistrationFlow.OwnAccount"/>). Under a
    /// recovery session the enrolment spends it (<see cref="RecoverySession.EnrolAsync{T}"/>); a
    /// refused attestation leaves it usable. <see cref="PasskeyRegisterCompleteResponse.CredentialId"/>
    /// names the passkey just added, so the caller can offer to remove the older ones.
    /// <para>
    /// Invalidates <see cref="ListCredentials"/> so a caller holding a session sees the new passkey
    /// in the response. A recovery session reaches this endpoint too and cannot read that list; the
    /// generated command settles a refresh that fails and logs it, so the 401 does not fail an
    /// enrolment that succeeded, and a query is returned only to a client that asked for it.
    /// </para>
    /// </remarks>
    [HttpPost("register/complete")]
    [RequireInteractiveSession]
    [DenyDemoSubject]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-register")]
    [RemoteCommand(Invalidates = ["ListCredentials"])]
    [ProducesResponseType(typeof(PasskeyRegisterCompleteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<PasskeyRegisterCompleteResponse>> RegisterComplete(
        [FromBody] PasskeyRegisterCompleteRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (await ResolveRegistrationSubjectAsync(ct) is not { } registering)
        {
            return Problem(detail: "Authentication required", statusCode: 401, title: "Unauthorized");
        }

        if (string.IsNullOrEmpty(request.ChallengeToken))
        {
            return Problem(detail: "Challenge token not found or expired", statusCode: 400, title: "Bad Request");
        }

        var tenantId = _tenantAccessor.TenantId;

        Task<PasskeyCredentialResult?> CompleteAsync(Guid expectedSubjectId) =>
            TryCompleteRegistrationAsync(
                request.AttestationResponseJson, request.ChallengeToken, PasskeyRegistrationFlow.OwnAccount, tenantId,
                expectedSubjectId, request.Label);

        PasskeyCredentialResult? result;
        if (registering.SignedIn)
        {
            result = await CompleteAsync(registering.SubjectId);
            if (result is not null)
                await _recoverySession.EndAsync(HttpContext, registering.SubjectId, ct);
        }
        else
        {
            var enrolment = await _recoverySession.EnrolAsync(
                HttpContext, (sessionSubjectId, _) => CompleteAsync(sessionSubjectId), outcome => outcome is not null, ct);
            if (enrolment.State == RecoveryEnrolmentState.NoSession)
                return Problem(detail: "Authentication required", statusCode: 401, title: "Unauthorized");
            result = enrolment.Result;
        }

        if (result is null)
        {
            await _auditService.LogAsync(AuthAuditEventType.FailedAuth, registering.SubjectId, success: false,
                ipAddress: HttpContext.GetClientAddress(),
                userAgent: Request.Headers.UserAgent.ToString(),
                detailsJson: JsonSerializer.Serialize(new { method = "passkey_registration" }));
            return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Bad Request");
        }

        return Ok(new PasskeyRegisterCompleteResponse
        {
            CredentialId = result.CredentialId,
            SubjectId = result.SubjectId,
        });
    }

    /// <summary>
    /// Asks for a recovery link to be emailed to an address. The answer is the same whether or not the address belongs to anyone: a link is sent to each active member of this site whose confirmed address it is, and starts a recovery session for one enrolment. 404 when this instance has no way to send email.
    /// </summary>
    /// <remarks>
    /// The lookup, the code and the delivery run after the response
    /// (<see cref="RecoveryLinkRequests"/>), so neither the answer nor its timing tells a caller
    /// whether an address is known, confirmed, or was sent anything. The flow exists only while a
    /// delivery route does (<see cref="IAccountLinkRoute.IsConfigured"/>), hence the 404.
    /// </remarks>
    [HttpPost("recovery-link")]
    [AllowAnonymous]
    [EnableRateLimiting("recovery-link")]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public IActionResult RequestRecoveryLink(
        [FromBody] RecoveryLinkRequest request,
        [FromServices] IAccountLinkDelivery delivery,
        [FromServices] RecoveryLinkRequests requests)
    {
        if (!delivery.IsConfigured)
        {
            return this.ProblemWithCode(
                AccountLinkProblemCodes.Unavailable, "Recovery by email is not available.", StatusCodes.Status404NotFound);
        }

        if (HttpContext.GetTenantContext() is { } tenant && !string.IsNullOrWhiteSpace(request.Email))
        {
            _ = requests.RequestAsync(
                tenant,
                request.Email.Trim(),
                AuthAuditActor.From(HttpContext.GetAuthContext()),
                HttpContext.GetClientAddress(),
                Request.Headers.UserAgent.ToString());
        }

        return NoContent();
    }

    /// <summary>
    /// Spends a recovery code an administrator or the operator issued for a member, or a recovery link emailed to the member, and starts the same recovery session <see cref="RecoveryVerify"/> does: one enrolment, a passkey or an identity-provider link, nothing else. A code is single-use. Unknown, spent, expired and other-tenant codes all fail alike.
    /// </summary>
    /// <remarks>
    /// The code is the whole proof. It is single-use and bound to one subject on one tenant. A code
    /// of <see cref="LoginCodeService.RecoveryPurposes"/> is minted only by someone with authority
    /// over that member: a member administrator
    /// (<see cref="V4.Identity.MemberRecoveryController.IssueRecoveryCode"/>) or the operator
    /// (<see cref="V4.PlatformAdmin.TenantController.IssueRecoveryCode"/>), which is how a tenant
    /// whose only owner is locked out gets back in. It is a bearer link that outlives the moment it
    /// was minted, so the member must still be one its issuer may recover
    /// (<see cref="MemberRecoveryEligibility.AllowsRedemption"/> for an administrator's code,
    /// <see cref="MemberRecoveryEligibility.AdmitsOperatorRecoveryAsync"/> for the operator's). An emailed link
    /// (<see cref="Nocturne.Infrastructure.Data.Entities.LoginCodePurpose.EmailRecovery"/>) proves
    /// only control of an address, so it admits a member who can still sign in, but only while the
    /// member still holds that address, confirmed
    /// (<see cref="ISubjectRepository.FindMembersByConfirmedEmailAsync"/>). Unknown, spent,
    /// expired, other-tenant, login and no-longer-applicable codes fail alike.
    /// </remarks>
    [HttpPost("recovery-mode/redeem")]
    [AllowAnonymous]
    [EnableRateLimiting("login-handoff")]
    [RemoteCommand]
    [ProducesResponseType(typeof(RecoveryModeRedeemResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<RecoveryModeRedeemResponse>> RecoveryModeRedeem(
        [FromBody] RecoveryModeRedeemRequest request,
        [FromServices] ILoginCodeService loginCodeService,
        [FromServices] MemberRecoveryEligibility eligibility)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return Problem(detail: "A recovery code is required", statusCode: 400, title: "Bad Request");
        }

        var tenantId = _tenantAccessor.TenantId;
        await using var unit = await DbUnitOfWork.OpenAsync(_dbContextFactory);
        var db = unit.Context;
        SubjectRecord? subject = null;
        string? session = null;
        var redeemed = await loginCodeService.RedeemAsync(
            db, request.Code.Trim(), LoginCodeService.SessionStartingPurposes,
            admits: async (code, ct) =>
            {
                var member = await _subjects.GetAsync(code.SubjectId, ct);
                var admitted = code.Purpose switch
                {
                    Nocturne.Infrastructure.Data.Entities.LoginCodePurpose.EmailRecovery =>
                        code.Email is { } email
                        && (await _subjects.FindMembersByConfirmedEmailAsync(tenantId, email, _time.GetUtcNow().UtcDateTime, ct)).Any(m => m.Id == code.SubjectId),
                    Nocturne.Infrastructure.Data.Entities.LoginCodePurpose.OperatorRecovery =>
                        await eligibility.AdmitsOperatorRecoveryAsync(tenantId, member, ct),
                    _ => MemberRecoveryEligibility.AllowsRedemption(
                        await eligibility.CheckAsync(db, tenantId, code.SubjectId, ct)),
                };
                subject = admitted ? member : null;
                return subject is not null;
            },
            // The session is started inside the claim, so a session that cannot start leaves the code
            // unspent. Whoever held the member's own recovery codes, the member's way back in is now
            // this enrolment, so codes they may have lost stop working, in the claim's own commit, and the
            // devices they trusted are forgotten.
            withSpend: async (code, ct) =>
            {
                session = await _recoverySession.IssueAsync(HttpContext, code.SubjectId, ct);
                await _recoveryCodeService.InvalidateAllAsync(code.SubjectId, unit);
                await ForgetTrustedDevicesAsync(code.SubjectId, "recovery_mode", ct);
            },
            HttpContext.GetClientAddress(),
            Request.Headers.UserAgent.ToString(),
            HttpContext.RequestAborted);

        if (redeemed is null || subject is null || session is null)
        {
            return Problem(
                detail: "This recovery code has expired or was already used.",
                statusCode: 400,
                title: "Bad Request");
        }

        _recoverySession.Present(HttpContext, session);

        return Ok(new RecoveryModeRedeemResponse { Username = subject.Username ?? subject.Name });
    }

    private async Task ForgetTrustedDevicesAsync(Guid subjectId, string reason, CancellationToken ct)
    {
        var untrusted = await _trustedDevices.RevokeAllAsync(subjectId, ct);
        if (untrusted > 0)
        {
            await _auditService.LogAsync(AuthAuditEventType.DeviceTrustRevoked, subjectId, success: true,
                ipAddress: HttpContext.GetClientAddress(),
                userAgent: Request.Headers.UserAgent.ToString(),
                detailsJson: JsonSerializer.Serialize(new { all = true, count = untrusted, reason }));
        }
    }

    /// <summary>
    /// Generate discoverable assertion options (no username required)
    /// </summary>
    [HttpPost("login/discoverable/options")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-login")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PasskeyOptionsResponse>> DiscoverableLoginOptions()
    {
        if (this.PasskeyHostRefusal(_passkeyService) is { } refusal)
            return refusal;

        var tenantId = _tenantAccessor.TenantId;
        var result = await _passkeyService.GenerateDiscoverableAssertionOptionsAsync(tenantId);

        return Ok(new PasskeyOptionsResponse
        {
            Options = result.OptionsJson,
            ChallengeToken = result.ChallengeToken,
        });
    }

    /// <summary>
    /// Generate assertion options for a specific user
    /// </summary>
    [HttpPost("login/options")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-login")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PasskeyOptionsResponse>> LoginOptions([FromBody] PasskeyLoginOptionsRequest request)
    {
        if (this.PasskeyHostRefusal(_passkeyService) is { } refusal)
            return refusal;

        if (string.IsNullOrEmpty(request.Username))
        {
            return Problem(detail: "Username is required", statusCode: 400, title: "Bad Request");
        }

        var tenantId = _tenantAccessor.TenantId;
        PasskeyAssertionOptions result;
        try
        {
            result = await _passkeyService.GenerateAssertionOptionsAsync(UsernameRules.Normalize(request.Username), tenantId);
        }
        catch (PasskeyRefusedException ex)
        {
            // An unknown username gets options that allow no credential, not a 500.
            _logger.LogDebug(ex, "Passkey login options requested for a username with no active member");
            result = await _passkeyService.GenerateDiscoverableAssertionOptionsAsync(tenantId);
        }

        return Ok(new PasskeyOptionsResponse
        {
            Options = result.OptionsJson,
            ChallengeToken = result.ChallengeToken,
        });
    }

    /// <summary>
    /// Complete passkey login with assertion response. A member who has never held recovery codes
    /// gets them in the response when the caller shows them
    /// (<see cref="PasskeyLoginCompleteRequest.ShowsRecoveryCodes"/>,
    /// <see cref="IRecoveryCodeService.GenerateFirstCodesForSignInAsync"/>).
    /// </summary>
    [HttpPost("login/complete")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-login")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyLoginCompleteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PasskeyLoginCompleteResponse>> LoginComplete(
        [FromBody] PasskeyLoginCompleteRequest request)
    {
        if (string.IsNullOrEmpty(request.ChallengeToken))
        {
            return Problem(detail: "Challenge token not found or expired", statusCode: 400, title: "Bad Request");
        }

        var tenantId = _tenantAccessor.TenantId;
        var ip = HttpContext.GetClientAddress();
        var ua = Request.Headers.UserAgent.ToString();

        PasskeyAssertionResult assertionResult;
        try
        {
            assertionResult = await _passkeyService.CompleteAssertionAsync(
                request.AssertionResponseJson, request.ChallengeToken, tenantId);
        }
        catch (PasskeyRefusedException ex)
        {
            _logger.LogWarning(ex, "Passkey login completion failed");
            return await RefuseLoginAsync(ex.Message, ip, ua);
        }
        catch (Fido2VerificationException ex)
        {
            _logger.LogWarning(ex, "Passkey login completion failed");
            return await RefuseLoginAsync(ex.Message, ip, ua);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Passkey login completion failed");
            return await RefuseLoginAsync(ex.Message, ip, ua);
        }

        // Member(tenantId): the assertion admitted the holder on this tenant only.
        var outcome = await _signIn.CompleteAsync(new SignInAttempt(
            assertionResult.SubjectId,
            SignInMethod.Passkey,
            new SignInFactor.Passkey(assertionResult.CredentialId),
            new SignInAdmission.Member(tenantId),
            new SecondFactorProof.Primary(Request.Cookies[SessionCookieExtensions.TrustedDeviceCookieName]),
            new SessionContext(DeviceDescription: "Passkey", IpAddress: ip, UserAgent: ua),
            RefusalAudit: new RefusalAudit.MethodRow()));

        await HttpContext.ApplySignInAsync(outcome, _oidcOptions);

        return outcome switch
        {
            SignInOutcome.SignedIn signedIn => Ok(new PasskeyLoginCompleteResponse
            {
                Success = true,
                AccessToken = signedIn.Session.AccessToken,
                ExpiresIn = signedIn.Session.ExpiresInSeconds,
                RecoveryCodes = await _recoveryCodeService.GenerateFirstCodesForSignInAsync(
                    assertionResult.SubjectId, request.ShowsRecoveryCodes),
            }),
            SignInOutcome.SecondFactorRequired required => Ok(new PasskeyLoginCompleteResponse
            {
                Success = true,
                TotpRequired = true,
                StepUpToken = required.StepUpToken,
            }),
            SignInOutcome.Refused { Reason: SignInRefusal.FactorRemoved } =>
                await RefuseLoginAsync(PasskeyService.RemovedDuringSignInMessage, ip, ua),
            SignInOutcome.Refused =>
                await RefuseLoginAsync(PasskeyService.OwnerNotAMemberMessage, ip, ua),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
        };
    }

    /// <summary>
    /// The answer and row of a refused assertion. A membership that ends between the assertion
    /// and the sign-in is answered the same as one the assertion found missing.
    /// </summary>
    private async Task<ActionResult<PasskeyLoginCompleteResponse>> RefuseLoginAsync(
        string errorMessage, string? ip, string ua)
    {
        await _auditService.LogAsync(AuthAuditEventType.FailedAuth, targetSubjectId: null, success: false,
            ipAddress: ip,
            userAgent: ua,
            errorMessage: errorMessage,
            detailsJson: JsonSerializer.Serialize(new { method = "passkey" }));

        return Problem(detail: "Passkey authentication failed", statusCode: 400, title: "Bad Request");
    }

    /// <summary>
    /// Verify a recovery code and issue a restricted recovery session
    /// </summary>
    /// <remarks>
    /// The session is stored in the commit that spends the code, so a failure before the member can be
    /// handed a session leaves the code unspent. The devices it stopped trusting stay untrusted, which
    /// costs each of them one authenticator code.
    /// </remarks>
    [HttpPost("recovery/verify")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-recovery")]
    [RemoteCommand]
    [ProducesResponseType(typeof(RecoveryVerifyResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<RecoveryVerifyResponse>> RecoveryVerify(
        [FromBody] RecoveryVerifyRequest request)
    {
        if (string.IsNullOrEmpty(request.Username) || string.IsNullOrEmpty(request.Code))
        {
            return Problem(detail: "Username and recovery code are required", statusCode: 400, title: "Bad Request");
        }

        var tenantId = _tenantAccessor.TenantId;

        // A deactivated member is looked up as no member, so it is refused as an unknown username
        // is and its code is not spent.
        var subject = await _subjects.FindMemberByUsernameAsync(
            tenantId, request.Username, activeOnly: true, _time.GetUtcNow().UtcDateTime, HttpContext.RequestAborted);

        // Unknown usernames go through the same verification; see IRecoveryCodeService.VerifyAndConsumeAsync.
        string? session = null;
        var remaining = 0;
        var verified = await _recoveryCodeService.VerifyAndConsumeAsync(
            subject?.Id, request.Code,
            async codeId =>
            {
                // Counted before the spend, so no read can fail once the code is gone.
                remaining = await _recoveryCodeService.GetRemainingCountAsync(subject!.Id) - 1;
                session = await SpendOnRecoverySessionAsync(subject.Id, codeId);
                return session is not null;
            });
        if (!verified)
        {
            await _auditService.LogAsync(AuthAuditEventType.FailedAuth, subject?.Id, success: false,
                ipAddress: HttpContext.GetClientAddress(),
                userAgent: Request.Headers.UserAgent.ToString(),
                detailsJson: JsonSerializer.Serialize(new { method = "recovery_code" }));
            return Problem(detail: "Invalid username or recovery code", statusCode: 400, title: "Bad Request");
        }

        var subjectId = subject!.Id;

        // Not a completed login: the recovery session only enrols a passkey, and the sign-in with
        // that passkey writes the success row.
        await _auditService.LogAsync(AuthAuditEventType.Login, subjectId, success: false,
            ipAddress: HttpContext.GetClientAddress(),
            userAgent: Request.Headers.UserAgent.ToString(),
            detailsJson: JsonSerializer.Serialize(new { method = "recovery_code", passkeyEnrolmentPending = true }));

        _recoverySession.Present(HttpContext, session!);

        return Ok(new RecoveryVerifyResponse
        {
            Success = true,
            RemainingCodes = remaining,
        });
    }

    /// <summary>
    /// Spends the member's own recovery code <paramref name="codeId"/> on a recovery session and returns the
    /// session's code, or null when another request spent the recovery code first. A recovery code is what
    /// someone who lost their factors uses, so nothing an earlier sign-in left behind may shorten the next
    /// one, and every trusted device goes before the code does.
    /// </summary>
    private async Task<string?> SpendOnRecoverySessionAsync(Guid subjectId, Guid codeId)
    {
        var ct = HttpContext.RequestAborted;
        await ForgetTrustedDevicesAsync(subjectId, "recovery_code", ct);

        return await _recoverySession.IssueSpendingAsync(
            HttpContext, subjectId,
            (unit, token) => new RecoveryCodeRepository(unit).TryConsumeAsync(codeId, _time.GetUtcNow().UtcDateTime, token),
            ct);
    }

    /// <summary>
    /// List all passkey credentials for the authenticated user
    /// </summary>
    [HttpGet("credentials")]
    [DenyDemoSubject]
    [RemoteQuery]
    [ProducesResponseType(typeof(PasskeyCredentialListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<PasskeyCredentialListResponse>> ListCredentials()
    {
        var auth = HttpContext.GetAuthContext();
        if (auth == null || !auth.IsAuthenticated || auth.SubjectId == null)
        {
            return Problem(detail: "Authentication required", statusCode: 401, title: "Unauthorized");
        }

        var credentials = await _passkeyService.GetCredentialsAsync(auth.SubjectId.Value);
        var primaryFactorCount = await _subjectService.CountPrimaryAuthFactorsAsync(auth.SubjectId.Value);
        var hasSingleSignInMethod = await _subjectService.HasSingleSignInMethodAsync(auth.SubjectId.Value);
        var relayStanding = await _subjectService.GetRelayPasskeyStandingAsync(auth.SubjectId.Value);

        return Ok(new PasskeyCredentialListResponse
        {
            LastPasskeyRequired = relayStanding.KeepsLastPasskey && credentials.Count == 1,
            Credentials = credentials.Select(c => new PasskeyCredentialDto
            {
                Id = c.Id,
                Label = c.Label,
                CreatedAt = c.CreatedAt,
                LastUsedAt = c.LastUsedAt,
            }).ToList(),
            PrimaryAuthFactorCount = primaryFactorCount,
            HasSingleSignInMethod = hasSingleSignInMethod,
        });
    }

    /// <summary>
    /// Remove a passkey credential. Cannot remove the last credential if user has no OIDC link.
    /// </summary>
    [HttpDelete("credentials/{id:guid}")]
    [RequireInteractiveSession]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["ListCredentials"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveCredential(Guid id)
    {
        var auth = HttpContext.GetAuthContext();
        if (auth == null || !auth.IsAuthenticated || auth.SubjectId == null)
        {
            return Problem(detail: "Authentication required", statusCode: 401, title: "Unauthorized");
        }

        if (await HttpContext.IsCallerSubjectInactiveAsync(HttpContext.RequestAborted))
            return Challenge();

        // Symmetric factor-count rule is enforced atomically inside the service inside a
        // serializable transaction to prevent TOCTOU races between concurrent removals.
        var result = await _subjectService.TryRemovePasskeyCredentialAsync(auth.SubjectId.Value, id);
        return result == FactorRemovalResult.Removed ? NoContent() : this.FactorRemovalRefusal(result, "Credential");
    }

    /// <summary>
    /// Regenerate recovery codes for the authenticated user. Invalidates all existing codes.
    /// </summary>
    [HttpPost("recovery/regenerate")]
    [RequireInteractiveSession]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["GetRecoveryStatus", "ListCredentials"])]
    [ProducesResponseType(typeof(RecoveryRegenerateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<RecoveryRegenerateResponse>> RegenerateRecoveryCodes()
    {
        var auth = HttpContext.GetAuthContext();
        if (auth == null || !auth.IsAuthenticated || auth.SubjectId == null)
        {
            return Problem(detail: "Authentication required", statusCode: 401, title: "Unauthorized");
        }

        if (await HttpContext.IsCallerSubjectInactiveAsync(HttpContext.RequestAborted))
            return Challenge();

        var codes = await _recoveryCodeService.GenerateCodesAsync(auth.SubjectId.Value);

        return Ok(new RecoveryRegenerateResponse
        {
            Codes = codes,
        });
    }

    /// <summary>
    /// Get the count of remaining recovery codes for the authenticated user
    /// </summary>
    [HttpGet("recovery/status")]
    [DenyDemoSubject]
    [RemoteQuery]
    [ProducesResponseType(typeof(RecoveryStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<RecoveryStatusResponse>> GetRecoveryStatus()
    {
        var auth = HttpContext.GetAuthContext();
        if (auth == null || !auth.IsAuthenticated || auth.SubjectId == null)
        {
            return Problem(detail: "Authentication required", statusCode: 401, title: "Unauthorized");
        }

        var remaining = await _recoveryCodeService.GetRemainingCountAsync(auth.SubjectId.Value);
        var hasCodes = await _recoveryCodeService.HasCodesAsync(auth.SubjectId.Value);
        var codesReset = await _recoveryCodeService.WereCodesResetAsync(auth.SubjectId.Value);

        return Ok(new RecoveryStatusResponse
        {
            RemainingCodes = remaining,
            HasCodes = hasCodes,
            TotalCodes = 8,
            CodesReset = codesReset,
        });
    }

    /// <summary>
    /// Returns tenant auth status: whether setup is required, whether recovery mode is active, and whether recovery by email is offered.
    /// </summary>
    /// <remarks>Both states are the setup gate's (<see cref="ITenantMembershipRepository.ReadSetupGateAsync"/>).</remarks>
    [HttpGet("status")]
    [AllowAnonymous]
    [RemoteQuery]
    [ProducesResponseType(typeof(AuthStatusResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAuthStatus([FromServices] IAccountLinkDelivery delivery)
    {
        var tenantId = _tenantAccessor.TenantId;

        // System-pinned read: this action is anonymous and reachable on a share host.
        var gate = await _members.ReadSetupGateAsync(tenantId, _time.GetUtcNow().UtcDateTime, HttpContext.RequestAborted);

        var tenant = await _tenants.GetAsync(tenantId, HttpContext.RequestAborted);

        return Ok(new AuthStatusResponse
        {
            SetupRequired = gate is not { HasCredentials: true },
            RecoveryMode = gate?.RecoveryMode == true,
            AllowAccessRequests = tenant?.AllowAccessRequests ?? false,
            OnboardingCompleted = tenant?.OnboardingCompletedAt != null,
            EmailRecoveryOffered = delivery.IsConfigured,
        });
    }

    /// <summary>
    /// Mark the current tenant's onboarding core as complete, enrolling it in the setup hub.
    /// </summary>
    [HttpPost("onboarding/complete")]
    [Authorize]
    [RequireScope(Scope.TenantSettings)]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["GetAuthStatus"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> CompleteOnboarding()
    {
        var tenantId = _tenantAccessor.TenantId;
        var tenant = await _tenants.GetAsync(tenantId, HttpContext.RequestAborted);
        if (tenant == null)
            return NotFound();

        if (tenant.OnboardingCompletedAt == null)
        {
            var now = DateTime.UtcNow;
            await _tenants.UpdateAsync(
                tenantId, new TenantEdit(OnboardingCompletedAt: now, SetupHubEnrolledAt: now), HttpContext.RequestAborted);
        }

        return NoContent();
    }

    /// <summary>
    /// Begin passkey registration for an anonymous access request.
    /// Creates a pending subject and returns WebAuthn registration options.
    /// Only available when <c>AllowAccessRequests</c> is enabled on the default tenant.
    /// </summary>
    /// <param name="request">The requestor's display name and optional message.</param>
    /// <returns>A <see cref="PasskeyOptionsResponse"/> with the WebAuthn options and challenge token, or <c>404</c> if access requests are disabled.</returns>
    [HttpPost("access-request/options")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-access-request")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PasskeyOptionsResponse>> AccessRequestOptions(
        [FromBody] AccessRequestOptionsRequest request)
    {
        if (this.PasskeyHostRefusal(_passkeyService) is { } refusal)
            return refusal;

        var tenantId = _tenantAccessor.TenantId;
        var tenant = await _tenants.GetAsync(tenantId, HttpContext.RequestAborted);

        if (tenant == null || !tenant.AllowAccessRequests)
            return NotFound();

        if (string.IsNullOrWhiteSpace(request.DisplayName))
            return Problem(detail: "Display name is required", statusCode: 400, title: "Bad Request");

        var displayName = request.DisplayName.Trim();

        if (await _subjects.AnyPendingAccessRequestNamedAsync(tenantId, displayName, HttpContext.RequestAborted))
            return Conflict(new ProblemDetails
            {
                Detail = "A pending access request with this name already exists",
                Status = 409,
                Title = "Conflict",
            });

        var username = await UsernameRules.FirstFreeAsync(
            displayName, candidate => _members.MemberHoldsUsernameAsync(tenantId, candidate, HttpContext.RequestAborted));

        var started = await _enrolment.BeginAsync(
            new NewSubject(
                displayName,
                IsActive: false,
                ApprovalStatus: nameof(ApprovalStatus.Pending),
                AccessRequestMessage: request.Message?.Trim(),
                AccessRequestTenantId: tenantId),
            username, PasskeyRegistrationFlow.AccessRequest, HttpContext.RequestAborted);

        return Ok(OptionsOf(started));
    }

    /// <summary>
    /// Complete passkey registration for an anonymous access request: stores the credential and
    /// files a membership request for the pending subject on the tenant this host resolved to, which
    /// the owners see and decide (<see cref="IMembershipRequestService"/>). The subject remains
    /// inactive until one approves.
    /// </summary>
    /// <remarks>
    /// The challenge must have been minted by <see cref="AccessRequestOptions"/>
    /// (<see cref="PasskeyRegistrationFlow.AccessRequest"/>), and the subject it names must still be
    /// inactive and pending under this display name, with no way to sign in and no membership in
    /// any tenant. Any other challenge is refused.
    /// <para>
    /// The request is filed in a scope that reads as no one on this tenant: the ceremony is anonymous
    /// and may run on a share host, whose reader sees neither members nor requests, so read as the
    /// caller it could not find the members to notify nor a request already filed. It returns only
    /// the outcome.
    /// </para>
    /// <para>
    /// The credential and the request stand or fall together. A credential whose request was not
    /// stored is removed, so the visitor can run the ceremony again under the same name. A stored
    /// request keeps its credential whatever fails after it, and so does one nobody can tell is stored
    /// (<see cref="EnrolmentStanding.Requested"/>). A request an earlier attempt filed counts as filed.
    /// </para>
    /// </remarks>
    /// <param name="request">The display name, attestation response, and challenge token from the WebAuthn ceremony.</param>
    /// <param name="scopes">Opens the scope the membership request is filed in.</param>
    /// <returns><c>200 OK</c> on success, or <c>400</c> / <c>404</c> on error.</returns>
    [HttpPost("access-request/complete")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-access-request")]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult> AccessRequestComplete(
        [FromBody] AccessRequestCompleteRequest request,
        [FromServices] IServiceScopeFactory scopes)
    {
        var tenantId = _tenantAccessor.TenantId;
        var tenant = await _tenants.GetAsync(tenantId, HttpContext.RequestAborted);

        if (tenant == null || !tenant.AllowAccessRequests || _tenantAccessor.Context is not { } tenantContext)
            return NotFound();

        var displayName = request.DisplayName?.Trim();
        if (string.IsNullOrEmpty(displayName))
            return Problem(detail: "Start the access request again", statusCode: 400, title: "Bad Request");

        var enrolling = await _enrolment.FindEnrollingAsync(
            request.ChallengeToken, PasskeyRegistrationFlow.AccessRequest, new EnrolmentMatch.AccessRequest(displayName),
            HttpContext.RequestAborted);
        if (enrolling is null)
            return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Bad Request");

        var outcome = await _enrolment.CompleteAsync<CreateMembershipRequestResult>(
            new PasskeyCeremony(enrolling, request.AttestationResponseJson, tenant.Id),
            async stored =>
            {
                await using var tenantScope = TenantJobScope.Open(scopes, tenantContext, AccessRequestActor);
                return await FileAccessRequestAsync(
                    tenantScope.ServiceProvider.GetRequiredService<IMembershipRequestService>(), tenant.Id, stored.SubjectId);
            });

        switch (outcome)
        {
            case EnrolmentOutcome<CreateMembershipRequestResult>.NotRegistered refused:
                LogRefusedRegistration(refused.Refusal, PasskeyRegistrationFlow.AccessRequest);
                return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Bad Request");
            case EnrolmentOutcome<CreateMembershipRequestResult>.Waiting:
                return Ok();
            case EnrolmentOutcome<CreateMembershipRequestResult>.NotJoined notFiled:
                return Problem(detail: notFiled.Answer?.Error, statusCode: 400, title: "Bad Request");
            default:
                throw new InvalidOperationException($"An access request cannot end as {outcome.GetType().Name}.");
        }
    }

    /// <summary>The join of an access request: files it with the message the options step stored.</summary>
    private async Task<EnrolmentJoin<CreateMembershipRequestResult>> FileAccessRequestAsync(
        IMembershipRequestService requests, Guid tenantId, Guid subjectId)
    {
        try
        {
            var message = (await _subjects.GetAsync(subjectId, CancellationToken.None))?.AccessRequestMessage;
            var result = await requests.CreateRequestAsync(tenantId, subjectId, message, CancellationToken.None);
            var filed = result.Outcome is CreateMembershipRequestOutcome.Created or CreateMembershipRequestOutcome.AlreadyPending;
            return new(filed ? new EnrolmentStanding.Requested() : new EnrolmentStanding.Unrequested(), result);
        }
        // Every type, because whatever stopped the filing leaves a passkey with no request.
        catch (Exception ex)
        {
            return new(await StandingAfterFailedFilingAsync(requests, tenantId, subjectId), null, ex);
        }
    }

    private async Task<EnrolmentStanding> StandingAfterFailedFilingAsync(
        IMembershipRequestService requests, Guid tenantId, Guid subjectId)
    {
        try
        {
            return await requests.GetMyRequestAsync(tenantId, subjectId, CancellationToken.None)
                is { Status: MembershipRequestRecord.Pending }
                ? new EnrolmentStanding.Requested()
                : new EnrolmentStanding.Unrequested();
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(ex, "Access request: could not read whether a request is stored, so the passkey is kept");
            return new EnrolmentStanding.Requested();
        }
    }

    /// <summary>
    /// Generate passkey registration options for an unauthenticated user accepting an invite.
    /// Validates the invite, refuses a username a member of the tenant holds, creates a new subject,
    /// and returns WebAuthn registration options.
    /// </summary>
    [HttpPost("invite/options")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-register")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PasskeyOptionsResponse>> InviteOptions(
        [FromBody] InviteOptionsRequest request,
        [FromServices] IMemberInviteService memberInviteService)
    {
        if (this.PasskeyHostRefusal(_passkeyService) is { } refusal)
            return refusal;

        if (string.IsNullOrWhiteSpace(request.Token) ||
            string.IsNullOrWhiteSpace(request.Username) ||
            string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Problem(detail: "Token, username, and display name are required", statusCode: 400, title: "Bad Request");
        }

        var tenantId = _tenantAccessor.TenantId;

        // Validate the invite against the tenant this request resolved to; a token minted for
        // another tenant must not mint a subject here.
        var invite = await memberInviteService.GetInviteByTokenAsync(request.Token, tenantId);
        if (invite == null || !invite.IsValid)
            return NotFound();

        var username = UsernameRules.Normalize(request.Username);
        if (UsernameRules.Refusal(username) is { } usernameRefusal)
            return this.BadRequestProblem(usernameRefusal);

        var displayName = request.DisplayName.Trim();

        if (await _members.MemberHoldsUsernameAsync(tenantId, username, HttpContext.RequestAborted))
            return this.UsernameTaken();

        var started = await _enrolment.BeginAsync(
            new NewSubject(displayName), username, PasskeyRegistrationFlow.MemberInvite, HttpContext.RequestAborted);

        _logger.LogInformation(
            "Invite: enrolling subject {SubjectId} for invite acceptance",
            started.SubjectId);

        return Ok(OptionsOf(started));
    }

    /// <summary>
    /// Complete passkey registration for an invite acceptance.
    /// Verifies attestation, accepts the invite, completes the sign-in, then generates recovery codes
    /// (<see cref="IRecoveryCodeService.GenerateFirstCodesAsync"/>) before the session cookies are set.
    /// </summary>
    /// <remarks>
    /// The ceremony is <see cref="PasskeyEnrolment.CompleteAsync{T}"/>.
    /// The challenge must have been minted by <see cref="InviteOptions"/>
    /// (<see cref="PasskeyRegistrationFlow.MemberInvite"/>), and the subject it names must still be
    /// active and approved under this username, with no way to sign in and no membership in any
    /// tenant. Any other challenge is refused.
    /// <para>
    /// The membership stores the username, so a member who took it since the options step refuses this
    /// enrolment as the options step does, and the account made for it goes with its passkey.
    /// </para>
    /// <para>
    /// The sign-in checks the membership the acceptance made. The invitee holds no authenticator,
    /// so it owes no code; were one owed, the answer carries the recovery codes and no session, and
    /// the invitee signs in with the passkey and the code. Once the invite is accepted, a failure
    /// leaves a member who signs in with the passkey on the login page.
    /// </para>
    /// </remarks>
    [HttpPost("invite/complete")]
    [AllowAnonymous]
    [EnableRateLimiting("passkey-register")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyRegistrationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PasskeyRegistrationResponse>> InviteComplete(
        [FromBody] InviteCompleteRequest request,
        [FromServices] IMemberInviteService memberInviteService)
    {
        if (string.IsNullOrEmpty(request.ChallengeToken) || string.IsNullOrEmpty(request.Token)
            || string.IsNullOrWhiteSpace(request.Username))
        {
            return Problem(detail: "Username, challenge token, and invite token are required", statusCode: 400, title: "Bad Request");
        }

        var tenantId = _tenantAccessor.TenantId;

        var username = UsernameRules.Normalize(request.Username);
        var match = new EnrolmentMatch.Invite(username);
        var enrolling = await _enrolment.FindEnrollingAsync(
            request.ChallengeToken, PasskeyRegistrationFlow.MemberInvite, match, HttpContext.RequestAborted);

        if (enrolling is null)
            return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Registration Failed");

        var enrolment = await _enrolment.CompleteAsync<AcceptMemberInviteResult>(
            new PasskeyCeremony(
                enrolling, request.AttestationResponseJson, tenantId,
                HttpContext.SignInForEnrolment(
                    SignInEnrolment.Invite, "Invite Passkey", _oidcOptions, showsCodesWhenACodeIsOwed: true),
                Removal: new EnrolmentRemoval(match, "invite_rollback")),
            async stored =>
            {
                try
                {
                    var accepted = await memberInviteService.AcceptEnrolmentAsync(
                        request.Token, stored.SubjectId, tenantId, username);
                    return new(
                        accepted.Success ? new EnrolmentStanding.Member(tenantId) : new EnrolmentStanding.Refused(), accepted);
                }
                catch (Exception ex) when (StoreFailure.Is(ex))
                {
                    return new(new EnrolmentStanding.Unknown(), null, ex);
                }
            });

        switch (enrolment)
        {
            case EnrolmentOutcome<AcceptMemberInviteResult>.NotRegistered refused:
                LogRefusedRegistration(refused.Refusal, PasskeyRegistrationFlow.MemberInvite);
                return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Registration Failed");
            case EnrolmentOutcome<AcceptMemberInviteResult>.NotJoined { Answer: var refusedInvite }:
                if (refusedInvite is { ErrorCode: IMemberInviteService.MakerMayNotGiveCode })
                {
                    return this.ProblemWithCode(
                        refusedInvite.ErrorCode, refusedInvite.ErrorDescription, StatusCodes.Status400BadRequest, "Invite Error");
                }

                return refusedInvite?.ErrorCode == AcceptMemberInviteResult.UsernameTakenCode
                    ? this.UsernameTaken()
                    : Problem(
                        detail: refusedInvite?.ErrorDescription ?? "Failed to accept invite",
                        statusCode: 400, title: "Invite Error");
            case EnrolmentOutcome<AcceptMemberInviteResult>.Completed { SignIn: SignInOutcome.SignedIn signedIn } completed:
                _logger.LogInformation(
                    "Invite complete: subject {SubjectId} registered with passkey via invite",
                    enrolling.SubjectId);
                return Ok(new PasskeyRegistrationResponse
                {
                    Success = true,
                    RecoveryCodes = completed.Codes,
                    AccessToken = signedIn.Session.AccessToken,
                    RefreshToken = signedIn.Session.RefreshToken,
                    ExpiresIn = signedIn.Session.ExpiresInSeconds,
                });
            case EnrolmentOutcome<AcceptMemberInviteResult>.Completed { SignIn: SignInOutcome.SecondFactorRequired } completed:
                return Ok(new PasskeyRegistrationResponse { Success = true, RecoveryCodes = completed.Codes });
            case EnrolmentOutcome<AcceptMemberInviteResult>.Completed { SignIn: SignInOutcome.Refused }:
                return Problem(
                    detail: "The invite was accepted, but the account is no longer a member.",
                    statusCode: 400, title: "Invite Error");
            default:
                throw new InvalidOperationException($"An invite acceptance cannot end as {enrolment.GetType().Name}.");
        }
    }

    private static PasskeyOptionsResponse OptionsOf(StartedEnrolment started) => new()
    {
        Options = started.Options.OptionsJson,
        ChallengeToken = started.Options.ChallengeToken,
    };

    /// <summary>
    /// The registration proof of an own-account passkey: the stored credential, or null when the
    /// attestation is refused (<see cref="PasskeyEnrolment.IsRegistrationRefusal"/>).
    /// </summary>
    private async Task<PasskeyCredentialResult?> TryCompleteRegistrationAsync(
        string attestationResponseJson, string challengeToken, PasskeyRegistrationFlow flow, Guid tenantId,
        Guid enrollingSubjectId, string? label = null)
    {
        try
        {
            return await _passkeyService.CompleteRegistrationAsync(
                attestationResponseJson, challengeToken, flow, tenantId, expectedSubjectId: enrollingSubjectId, label);
        }
        catch (Exception ex) when (PasskeyEnrolment.IsRegistrationRefusal(ex))
        {
            LogRefusedRegistration(ex, flow);
            return null;
        }
    }

    private void LogRefusedRegistration(Exception refusal, PasskeyRegistrationFlow flow) =>
        _logger.LogWarning(refusal, "Passkey registration for {Flow} was refused", flow);

    /// <summary>
    /// Generate passkey registration options for someone without an account who holds a tenant
    /// creation invite. Checks the link, the subdomain and the username before creating the
    /// subject the ceremony enrols; nothing is claimed until the complete step.
    /// </summary>
    [HttpPost("tenant-invite/options")]
    [AllowAnonymous]
    [DenyDemoSubject]
    [EnableRateLimiting("passkey-register")]
    [RemoteCommand]
    [ProducesResponseType(typeof(PasskeyOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> TenantInviteOptions(
        [FromBody] TenantInviteOptionsRequest request,
        [FromServices] ITenantCreationInviteService tenantInvites)
    {
        if (this.PasskeyHostRefusal(_passkeyService) is { } refusal)
            return refusal;

        if (string.IsNullOrWhiteSpace(request.DisplayName) || string.IsNullOrWhiteSpace(request.SiteName))
            return Problem(detail: "Your name and the site name are required", statusCode: 400, title: "Bad Request");

        var username = UsernameRules.Normalize(request.Username ?? "");
        if (UsernameRules.Refusal(username) is { } usernameRefusal)
            return this.BadRequestProblem(usernameRefusal);

        var info = await tenantInvites.GetInfoAsync(request.Token, HttpContext.RequestAborted);
        if (info.Refusal is { } inviteRefusal)
            return this.ToResult(inviteRefusal);

        var slugCheck = await _tenantService.ValidateSlugAsync(request.Slug, HttpContext.RequestAborted);
        if (!slugCheck.IsValid)
            return Problem(detail: slugCheck.Message, statusCode: 400, title: "Bad Request");

        var displayName = request.DisplayName.Trim();

        var started = await _enrolment.BeginAsync(
            new NewSubject(displayName), username, PasskeyRegistrationFlow.CreationLink, HttpContext.RequestAborted);

        return Ok(OptionsOf(started));
    }

    /// <summary>
    /// Complete passkey registration for a tenant creation invite: takes one use of the link,
    /// verifies the attestation, creates the tenant with the new subject as its owner, completes the
    /// sign-in, and then generates recovery codes (<see cref="IRecoveryCodeService.GenerateFirstCodesAsync"/>)
    /// before the session cookies are set.
    /// </summary>
    /// <remarks>
    /// The ceremony is <see cref="PasskeyEnrolment.CompleteAsync{T}"/>.
    /// The use is taken before the ceremony and given back if it fails, so two people on a
    /// single-use link cannot both finish. A tenant that cannot be created after the passkey is
    /// stored leaves an account with no tenant, so the response still signs it in and names the
    /// refusal: the page then redeems the link again for the signed-in account through
    /// <c>TenantCreationInviteController.Redeem</c>. Passkey sign-in needs a tenant, so this
    /// session is that account's way in. After a refused tenant only, a sign-in that fails removes
    /// the account (<see cref="EnrolmentStanding.WithoutTenant"/>), whatever the failure was, and the
    /// link and username can be used again; a created tenant's failure
    /// keeps it, since its membership lets it sign in.
    /// <para>
    /// The challenge must have been minted by <see cref="TenantInviteOptions"/>
    /// (<see cref="PasskeyRegistrationFlow.CreationLink"/>), which checked the username, and the
    /// subject it names must still be active and approved under this username, with no way to sign
    /// in and no membership in any tenant. Any other challenge is refused.
    /// </para>
    /// <para>
    /// That subject holds no authenticator, so the sign-in owes no code. Were one owed, the answer
    /// carries the recovery codes and no session: the owner signs in with the passkey and the code.
    /// </para>
    /// </remarks>
    [HttpPost("tenant-invite/complete")]
    [AllowAnonymous]
    [DenyDemoSubject]
    [EnableRateLimiting("passkey-register")]
    [RemoteCommand]
    [ProducesResponseType(typeof(TenantInviteRegistrationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> TenantInviteComplete(
        [FromBody] TenantInviteCompleteRequest request,
        [FromServices] ITenantCreationInviteService tenantInvites)
    {
        if (string.IsNullOrEmpty(request.ChallengeToken) || string.IsNullOrWhiteSpace(request.Username))
            return Problem(detail: "Username and challenge token are required", statusCode: 400, title: "Bad Request");

        var username = UsernameRules.Normalize(request.Username);
        var match = new EnrolmentMatch.Invite(username);
        var enrolling = await _enrolment.FindEnrollingAsync(
            request.ChallengeToken, PasskeyRegistrationFlow.CreationLink, match, HttpContext.RequestAborted);
        if (enrolling is null)
            return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Registration Failed");

        var slugCheck = await _tenantService.ValidateSlugAsync(request.Slug, HttpContext.RequestAborted);
        if (!slugCheck.IsValid)
            return Problem(detail: slugCheck.Message, statusCode: 400, title: "Bad Request");

        var claim = await tenantInvites.ClaimAsync(request.Token, HttpContext.RequestAborted);
        if (claim.Refusal is { } claimRefusal)
            return this.ToResult(claimRefusal);

        var enrolment = await _enrolment.CompleteAsync<TenantInviteOutcome<TenantCreationInviteRedeemed>>(
            new PasskeyCeremony(
                enrolling, request.AttestationResponseJson, Guid.Empty,
                HttpContext.SignInForEnrolment(
                    SignInEnrolment.TenantInvite, "Invite Passkey", _oidcOptions, showsCodesWhenACodeIsOwed: true),
                NotStored: () => tenantInvites.ReleaseAsync(claim.Value),
                Removal: new EnrolmentRemoval(match, "creation_link_rollback")),
            async stored =>
            {
                TenantInviteOutcome<TenantCreationInviteRedeemed> created;
                try
                {
                    created = await tenantInvites.CreateTenantAsync(
                        claim.Value, request.Slug, request.SiteName, stored.SubjectId, CancellationToken.None);
                }
                catch (Exception ex) when (StoreFailure.Is(ex))
                {
                    _logger.LogError(ex, "Tenant invite: the passkey was stored but the tenant could not be created");
                    created = TenantInviteOutcome<TenantCreationInviteRedeemed>.Refused(
                        TenantInviteRefusalCode.InvalidRequest, "We could not make your site.");
                }

                // The owner membership is made with the tenant, so a created tenant is checked for it.
                return new(
                    created.Value is { } tenant
                        ? new EnrolmentStanding.Member(tenant.TenantId)
                        : new EnrolmentStanding.WithoutTenant(),
                    created);
            });

        // A refused tenant is reported beside the session rather than in place of it: the page shows the
        // recovery codes, then lets the new owner pick another subdomain on the signed-in path.
        switch (enrolment)
        {
            case EnrolmentOutcome<TenantInviteOutcome<TenantCreationInviteRedeemed>>.NotRegistered refused:
                LogRefusedRegistration(refused.Refusal, PasskeyRegistrationFlow.CreationLink);
                return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Registration Failed");
            case EnrolmentOutcome<TenantInviteOutcome<TenantCreationInviteRedeemed>>.Undone undone:
                _logger.LogError(
                    undone.Failure,
                    "Tenant invite: the sign-in failed after the tenant was refused, so the new account is removed");
                return Problem(
                    detail: "We could not finish setting up your account. Open the link again to start over.",
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Registration Failed");
            case EnrolmentOutcome<TenantInviteOutcome<TenantCreationInviteRedeemed>>.Completed
            { SignIn: SignInOutcome.SignedIn signedIn } completed:
                return Ok(new TenantInviteRegistrationResponse
                {
                    Success = true,
                    RecoveryCodes = completed.Codes,
                    AccessToken = signedIn.Session.AccessToken,
                    RefreshToken = signedIn.Session.RefreshToken,
                    ExpiresIn = signedIn.Session.ExpiresInSeconds,
                    Tenant = completed.Answer?.Value,
                    TenantRefusal = completed.Answer?.Refusal?.Message,
                });
            case EnrolmentOutcome<TenantInviteOutcome<TenantCreationInviteRedeemed>>.Completed
            { SignIn: SignInOutcome.SecondFactorRequired } completed:
                return Ok(new TenantInviteRegistrationResponse
                {
                    Success = true,
                    RecoveryCodes = completed.Codes,
                    Tenant = completed.Answer?.Value,
                    TenantRefusal = completed.Answer?.Refusal?.Message,
                });
            case EnrolmentOutcome<TenantInviteOutcome<TenantCreationInviteRedeemed>>.Completed { SignIn: SignInOutcome.Refused }:
                return Problem(detail: "Passkey registration failed", statusCode: 400, title: "Registration Failed");
            default:
                throw new InvalidOperationException($"A creation link cannot end as {enrolment.GetType().Name}.");
        }
    }
}

#region Request/Response DTOs

/// <summary>
/// Response containing WebAuthn options and the encrypted challenge token
/// </summary>
public class PasskeyOptionsResponse
{
    public string Options { get; set; } = string.Empty;
    public string ChallengeToken { get; set; } = string.Empty;
}

/// <summary>
/// Request for passkey registration options. There is deliberately no subject id here — the
/// server resolves the subject from the caller's credentials, because a caller-supplied one is an
/// anonymous account-takeover.
/// </summary>
public class PasskeyRegisterOptionsRequest
{
    /// <remarks>
    /// Only the label the authenticator shows for the credential.
    /// </remarks>
    public string Username { get; set; } = string.Empty;
}

/// <summary>The address a recovery link is asked for.</summary>
public class RecoveryLinkRequest
{
    public string? Email { get; set; }
}

/// <summary>
/// A recovery code an administrator or the operator issued for a member, or one from an emailed
/// recovery link.
/// </summary>
public class RecoveryModeRedeemRequest
{
    public string Code { get; set; } = string.Empty;
}

/// <summary>
/// A spent recovery-mode code. The account it names can now enrol one passkey or link one identity provider.
/// </summary>
public class RecoveryModeRedeemResponse
{
    /// <summary>The account the code was issued for, for labelling the new passkey.</summary>
    public string Username { get; set; } = string.Empty;
}

/// <summary>
/// Request to complete passkey registration
/// </summary>
public class PasskeyRegisterCompleteRequest
{
    public string AttestationResponseJson { get; set; } = string.Empty;
    public string ChallengeToken { get; set; } = string.Empty;
    public string? Label { get; set; }
}

/// <summary>
/// Response for completed passkey registration
/// </summary>
public class PasskeyRegisterCompleteResponse
{
    public Guid CredentialId { get; set; }
    public Guid SubjectId { get; set; }
}

/// <summary>
/// Request for passkey login options
/// </summary>
public class PasskeyLoginOptionsRequest
{
    public string Username { get; set; } = string.Empty;
}

/// <summary>
/// Request to complete passkey login
/// </summary>
public class PasskeyLoginCompleteRequest
{
    public string AssertionResponseJson { get; set; } = string.Empty;
    public string ChallengeToken { get; set; } = string.Empty;

    /// <summary>
    /// Whether the caller shows the recovery codes of its <see cref="PasskeyLoginCompleteResponse"/> to the person.
    /// Only such a caller is given first codes: codes it dropped would be stored and never seen.
    /// </summary>
    public bool ShowsRecoveryCodes { get; set; }
}

/// <summary>
/// Response for completed passkey login. When <see cref="TotpRequired"/> is set the passkey was
/// accepted but no session exists yet: the caller must post <see cref="StepUpToken"/> with an
/// authenticator code to <c>/api/auth/totp/login</c>.
/// </summary>
public class PasskeyLoginCompleteResponse
{
    public bool Success { get; set; }
    public string AccessToken { get; set; } = string.Empty;
    public int ExpiresIn { get; set; }
    public bool TotpRequired { get; set; }
    public string? StepUpToken { get; set; }

    /// <summary>
    /// The member's first recovery codes, when this sign-in issued them
    /// (<see cref="IRecoveryCodeService.GenerateFirstCodesForSignInAsync"/>). They are shown nowhere else.
    /// </summary>
    public List<string>? RecoveryCodes { get; set; }
}

/// <summary>
/// Request to verify a recovery code
/// </summary>
public class RecoveryVerifyRequest
{
    public string Username { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}

/// <summary>
/// Response for recovery code verification
/// </summary>
public class RecoveryVerifyResponse
{
    public bool Success { get; set; }
    public int RemainingCodes { get; set; }
}

/// <summary>
/// Response containing the list of passkey credentials
/// </summary>
public class PasskeyCredentialListResponse
{
    public List<PasskeyCredentialDto> Credentials { get; set; } = new();
    public int PrimaryAuthFactorCount { get; set; }

    /// <summary>
    /// True when this account can be signed into exactly one way, with no unused recovery codes
    /// behind it.
    /// </summary>
    public bool HasSingleSignInMethod { get; set; }

    /// <summary>
    /// True when the only passkey cannot be removed: the caller owns a site and Nocturne Relay is the
    /// only other way in (protocol 1.5 section 7).
    /// </summary>
    public bool LastPasskeyRequired { get; set; }
}

/// <summary>
/// A passkey credential summary (never includes the public key)
/// </summary>
public class PasskeyCredentialDto
{
    public Guid Id { get; set; }
    public string? Label { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
}

/// <summary>
/// Response containing regenerated recovery codes
/// </summary>
public class RecoveryRegenerateResponse
{
    public List<string> Codes { get; set; } = new();
}

/// <summary>
/// Response containing recovery code status
/// </summary>
public class RecoveryStatusResponse
{
    public int RemainingCodes { get; set; }
    public bool HasCodes { get; set; }
    public int TotalCodes { get; set; }

    /// <summary>
    /// True when the subject's codes were invalidated and none have been generated since.
    /// </summary>
    public bool CodesReset { get; set; }
}

/// <summary>
/// Instance auth status
/// </summary>
public class AuthStatusResponse
{
    public bool SetupRequired { get; set; }
    public bool RecoveryMode { get; set; }
    public bool AllowAccessRequests { get; set; }
    public bool OnboardingCompleted { get; set; }

    /// <summary>
    /// Whether a member can ask for a recovery link by email: this instance can mint and send one
    /// (<see cref="IAccountLinkRoute.IsConfigured"/>).
    /// </summary>
    public bool EmailRecoveryOffered { get; set; }
}

/// <summary>
/// Response for a completed passkey registration that issues a session
/// (recovery codes plus session tokens).
/// </summary>
public class PasskeyRegistrationResponse
{
    public bool Success { get; set; }
    public List<string> RecoveryCodes { get; set; } = new();
    public string AccessToken { get; set; } = string.Empty;
    public string? RefreshToken { get; set; }
    public int ExpiresIn { get; set; }
}

public class AccessRequestOptionsRequest
{
    public string DisplayName { get; set; } = string.Empty;
    public string? Message { get; set; }
}

/// <summary>
/// Request to complete an anonymous access request. The challenge token is the one the access
/// request options step returned; it names the subject that step created.
/// </summary>
public class AccessRequestCompleteRequest
{
    public string DisplayName { get; set; } = string.Empty;
    public string AttestationResponseJson { get; set; } = string.Empty;
    public string ChallengeToken { get; set; } = string.Empty;
}

public class InviteOptionsRequest
{
    public string Token { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

/// <summary>
/// Request to complete an invite acceptance. The challenge token is the one the invite options step
/// returned; it names the subject that step created.
/// </summary>
public class InviteCompleteRequest
{
    public string Token { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string AttestationResponseJson { get; set; } = string.Empty;
    public string ChallengeToken { get; set; } = string.Empty;
}

public class TenantInviteOptionsRequest
{
    public string Token { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string SiteName { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

/// <summary>
/// Request to complete a tenant creation invite. The challenge token is the one the tenant invite
/// options step returned; it names the subject that step created.
/// </summary>
public class TenantInviteCompleteRequest
{
    public string Token { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string SiteName { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string AttestationResponseJson { get; set; } = string.Empty;
    public string ChallengeToken { get; set; } = string.Empty;
}

/// <summary>
/// A completed tenant creation invite registration: the new account's session, and the tenant it
/// owns or why that tenant could not be created.
/// </summary>
public class TenantInviteRegistrationResponse : PasskeyRegistrationResponse
{
    public TenantCreationInviteRedeemed? Tenant { get; set; }

    public string? TenantRefusal { get; set; }
}

#endregion

