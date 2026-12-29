using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// Tenants on the instance. List, read, create, provision and update tenants. Deleting a tenant
/// removes it and all of its data, and cannot be undone. To deactivate a tenant, update it. Add and
/// remove members, manage their sign-in credentials, and issue login and recovery codes. Reading or
/// updating one tenant, and the member actions, also need the caller to be an owner of that tenant,
/// or the instance key.
/// </summary>
/// <remarks>
/// In multi-tenant deployments, platform administrators can create new tenants, update tenant
/// settings (display name, access-request flag, active flag), and delete tenants. Restricted to users
/// with the <c>platform_admin</c> role.
/// </remarks>
/// <seealso cref="ITenantService"/>
[ApiController]
[System.ComponentModel.DisplayName("Tenants")]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/tenants")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
[AllowDuringSetup]
public class TenantController : ControllerBase
{
    private readonly ITenantService _tenantService;
    private readonly ITenantRoleService _tenantRoleService;

    public TenantController(
        ITenantService tenantService,
        ITenantRoleService tenantRoleService)
    {
        _tenantService = tenantService;
        _tenantRoleService = tenantRoleService;
    }

    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<ListedTenantDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var tenants = await _tenantService.GetAllAsync(ct);
        var managed = await ManagedByCallerAsync(tenants, ct);
        return Ok(tenants
            .Select(t => new ListedTenantDto(t.Id, t.Slug, t.DisplayName, t.IsActive, t.SysCreatedAt, managed.Contains(t.Id)))
            .ToList());
    }

    /// <summary>Those of <paramref name="tenants"/> that <see cref="IsCallerTenantOwnerAsync"/> lets the caller through for.</summary>
    private async Task<HashSet<Guid>> ManagedByCallerAsync(List<TenantDto> tenants, CancellationToken ct)
    {
        var candidates = HttpContext.GetAuthContext() is { SubjectId: { } subjectId, AuthType: not AuthType.InstanceKey }
            ? await _tenantService.GetTenantsForSubjectAsync(subjectId, ct)
            : tenants;

        var managed = new HashSet<Guid>();
        foreach (var tenant in candidates)
        {
            if (await IsCallerTenantOwnerAsync(tenant.Id, ct))
                managed.Add(tenant.Id);
        }

        return managed;
    }

    [HttpGet("{id:guid}")]
    [RemoteQuery]
    [ProducesResponseType(typeof(TenantDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        var tenant = await _tenantService.GetByIdAsync(id, ct);
        return tenant == null ? NotFound() : Ok(tenant);
    }

    /// <summary>
    /// Creates a tenant. A signed-in caller becomes its owner, on the terms of
    /// <see cref="Identity.MyTenantsController.CreateTenant"/>; the instance key creates one with no owner.
    /// </summary>
    [HttpPost]
    [DenyDemoSubject]
    [DenyRemoteSession]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(typeof(TenantCreatedDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Create(
        [FromBody] CreateTenantRequest request,
        [FromServices] IOptions<OperatorConfiguration> operatorConfig,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        TenantCreatedDto tenant;
        if (HttpContext.GetAuthContext()?.SubjectId is { } creatorId)
        {
            if (!operatorConfig.Value.AllowSelfServiceCreation)
                return Forbid();

            var validation = await _tenantService.ValidateSlugAsync(request.Slug, ct);
            if (!validation.IsValid)
                return this.BadRequestProblem(validation.Message);

            tenant = await _tenantService.CreateAsync(request.Slug, request.DisplayName, creatorId, ct);
        }
        else
        {
            tenant = await _tenantService.CreateWithoutOwnerAsync(request.Slug, request.DisplayName, ct);
        }

        return CreatedAtAction(nameof(GetById), new { id = tenant.Id }, tenant);
    }

    [HttpPut("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetAll", "GetById"])]
    [ProducesResponseType(typeof(TenantDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(
        Guid id, [FromBody] UpdateTenantRequest request, CancellationToken ct)
    {
        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        try
        {
            return Ok(await _tenantService.UpdateAsync(id, request.DisplayName, request.IsActive, request.AllowAccessRequests, ct));
        }
        catch (TenantDeletionStartedException)
        {
            return this.ProblemWithCode(
                TenantDeletionStartedException.Code,
                "The deletion of this site has started, so it cannot be made active again.",
                StatusCodes.Status409Conflict);
        }
    }

    /// <inheritdoc cref="ITenantService.AddMemberAsync"/>
    [HttpPost("{id:guid}/members")]
    [RemoteCommand(Invalidates = ["GetById"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddMember(
        Guid id, [FromBody] AddMemberRequest request, CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        try
        {
            return await _tenantService.AddMemberAsync(
                    id, request.SubjectId, request.RoleIds, CallerAsOwner(), request.DirectPermissions, ct: ct)
                ? NoContent()
                : Problem(detail: "The subject is already a member.", statusCode: 409, title: "Conflict");
        }
        catch (CallerAccessLoweredException)
        {
            return Forbid();
        }
    }

    /// <inheritdoc cref="ITenantService.RemoveMemberAsync"/>
    [HttpDelete("{id:guid}/members/{subjectId:guid}")]
    [RemoteCommand(Invalidates = ["GetById"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveMember(Guid id, Guid subjectId, CancellationToken ct)
    {
        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        // An owner may remove any member, so nothing about the member bounds them.
        MemberRemovalResult result;
        try
        {
            result = await _tenantService.RemoveMemberAsync(id, subjectId, allows: null, CallerAsOwner(), ct);
        }
        catch (CallerAccessLoweredException)
        {
            return Forbid();
        }

        if (result.AccessFromTeam)
            return this.ProblemWithCode(MemberAccessFromTeam.Code, MemberAccessFromTeam.Detail, StatusCodes.Status409Conflict);

        return result.Ok
            ? NoContent()
            : this.BadRequestProblem(result.ErrorDescription, title: result.ErrorDescription);
    }

    /// <inheritdoc cref="ITenantService.DeleteAsync"/>
    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        try
        {
            await _tenantService.DeleteAsync(id, ct);
        }
        catch (KeyNotFoundException)
        {
            // The 404 this action already advertises. ITenantService.DeleteAsync throws for an
            // unknown id, and without this the caller gets a 500 — which reads as "the platform
            // is broken", not "there is nothing here to delete". Callers that delete a tenant as
            // part of a larger teardown (nocturne-cloud's retention purge) treat 404 as success
            // so a partially-completed run can be retried; a 500 makes them fail forever on a
            // tenant that was already removed out of band.
            return NotFound();
        }

        return NoContent();
    }

    /// <inheritdoc cref="ITenantService.ProvisionWithOwnerAsync"/>
    [HttpPost("provision")]
    [RemoteCommand(Invalidates = ["GetAll"])]
    [ProducesResponseType(typeof(ProvisionResult), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Provision(
        [FromBody] ProvisionRequest request, [FromServices] IRelaySignIn relaySignIn, CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (request.Credential is null && request.OidcIdentity is null)
            return this.BadRequestProblem("Either Credential or OidcIdentity must be provided");
        if (request.Credential is not null && request.OidcIdentity is not null)
            return this.BadRequestProblem("Provide either Credential or OidcIdentity, not both");

        // An owner keeps a way in that outlasts the relay, and a relay identity is the relay's
        // pairwise subject, which only a sign-in through the relay can prove.
        if (request.OidcIdentity is { } identity
            && OidcIssuer.Stored(identity.Issuer) == OidcIssuer.Stored(relaySignIn.Issuer))
            return this.BadRequestProblem("The owner of a provisioned site cannot sign in through Nocturne Relay.");

        var result = await _tenantService.ProvisionWithOwnerAsync(
            request.Slug,
            request.DisplayName,
            request.OwnerUsername,
            request.OwnerEmail,
            request.Credential,
            request.OidcIdentity,
            ct);

        return StatusCode(StatusCodes.Status201Created, result);
    }

    // ── Credential management (admin proxy for account portal) ──────────

    /// <summary>Lists passkey credentials and OIDC identities for a member subject.</summary>
    [HttpGet("{id:guid}/members/{subjectId:guid}/credentials")]
    [ProducesResponseType(typeof(SubjectCredentialsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetMemberCredentials(
        Guid id, Guid subjectId,
        [FromServices] IPasskeyService passkeyService,
        [FromServices] ISubjectService subjectService,
        CancellationToken ct)
    {
        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        var passkeys = await passkeyService.GetCredentialsAsync(subjectId);
        var oidcIdentities = await subjectService.GetLinkedOidcIdentitiesAsync(subjectId);

        return Ok(new SubjectCredentialsDto(
            passkeys.Select(p => new PasskeyCredentialDto(p.Id, p.Label, p.CreatedAt)).ToList(),
            oidcIdentities.Select(i => new OidcIdentityDto(i.Id, i.ProviderName, i.Email)).ToList()));
    }

    /// <summary>
    /// Attaches an OIDC identity to a member subject. Returns 404 for a subject whose account is on
    /// another server, which holds no way to sign in here, and 400 when the provider id names no
    /// provider or the issuer is not that provider's.
    /// </summary>
    [HttpPost("{id:guid}/members/{subjectId:guid}/credentials/oidc")]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AttachOidcIdentity(
        Guid id, Guid subjectId,
        [FromBody] AdminAttachOidcRequest request,
        [FromServices] ISubjectService subjectService,
        [FromServices] ISubjectRepository subjects,
        [FromServices] IOidcProviderService providers,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        if (await subjects.GetSignInStateAsync(subjectId, ct) is not { } state || !AccountOfThisServer.Is(state.Kind))
            return NotFound();

        // A relay identity is the relay's pairwise subject, which only a sign-in through the relay can prove.
        if (await providers.GetProviderByIdAsync(request.ProviderId) is not { IsNocturneRelay: false } provider)
            return this.ProblemWithCode(
                AdminOidcAttachProblemCodes.UnknownProvider, "No sign-in provider has this id.", StatusCodes.Status400BadRequest);

        if (OidcIssuer.Stored(provider.IssuerUrl) != OidcIssuer.Stored(request.Issuer))
            return this.ProblemWithCode(
                AdminOidcAttachProblemCodes.IssuerMismatch, "The issuer is not the issuer of this provider.", StatusCodes.Status400BadRequest);

        var (outcome, _) = await subjectService.AttachOidcIdentityAsync(
            subjectId, request.ProviderId, request.OidcSubjectId, request.Issuer, request.Email, emailVerified: false,
            audit: new OidcLinkAudit(TenantId: id));

        return outcome switch
        {
            OidcLinkOutcome.Created => NoContent(),
            OidcLinkOutcome.AlreadyLinkedToSelf => NoContent(),
            // An external client branches on this code.
            OidcLinkOutcome.AlreadyLinkedToOther => this.BadRequestProblem(
                "This provider account is already linked to another Nocturne user.",
                extensions: new Dictionary<string, object?> { ["error"] = nameof(OidcLinkOutcome.AlreadyLinkedToOther) }),
            _ => throw new InvalidOperationException($"Unexpected OidcLinkOutcome: {outcome}"),
        };
    }

    /// <summary>Removes a passkey credential from a member subject.</summary>
    [HttpDelete("{id:guid}/members/{subjectId:guid}/credentials/passkey/{credentialId:guid}")]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemovePasskeyCredential(
        Guid id, Guid subjectId, Guid credentialId,
        [FromServices] ISubjectService subjectService,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        var result = await subjectService.TryRemovePasskeyCredentialAsync(subjectId, credentialId, auditTenantId: id);
        return result == FactorRemovalResult.Removed ? NoContent() : this.FactorRemovalRefusal(result, "Passkey");
    }

    /// <summary>Removes an OIDC identity from a member subject.</summary>
    [HttpDelete("{id:guid}/members/{subjectId:guid}/credentials/oidc/{identityId:guid}")]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveOidcIdentity(
        Guid id, Guid subjectId, Guid identityId,
        [FromServices] ISubjectService subjectService,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        var result = await subjectService.TryRemoveOidcIdentityAsync(subjectId, identityId, auditTenantId: id);
        return result == FactorRemovalResult.Removed ? NoContent() : this.FactorRemovalRefusal(result, "OIDC identity");
    }

    /// <summary>
    /// Mints a single-use code that signs a member in on the tenant's own host, for a caller that
    /// has already established which browser the member is at.
    /// </summary>
    /// <remarks>
    /// The code is redeemed at <c>POST /api/auth/handoff</c> on that host for a session that reads
    /// and writes the member's data, without their second factor. A member whose access has ended
    /// is refused as a non-member is, and a code issued before it ended stops redeeming when it
    /// does. The session is not the member's own sign-in, so it cannot manage their sign-in factors
    /// or issue credentials (<see cref="RequireInteractiveSessionAttribute"/>) and carries no
    /// platform-admin standing until the member signs in on it. The issue row of the audit trail
    /// names the platform-admin caller as the actor, and it and the redeem row both name the code.
    /// </remarks>
    [HttpPost("{id:guid}/members/{subjectId:guid}/login-code")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(LoginCode), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> IssueLoginCode(
        Guid id, Guid subjectId,
        [FromServices] INocturneDbContextFactory dbContextFactory,
        [FromServices] ILoginCodeService loginCodeService,
        [FromServices] ISubjectRepository subjects,
        [FromServices] ITenantMemberService tenantMembers,
        CancellationToken ct) =>
        IssueCodeAsync(
            id, subjectId, LoginCodePurpose.Login, dbContextFactory, loginCodeService,
            async token => await subjects.GetSignInStateAsync(subjectId, token) is { IsActive: true } state
                && AccountOfThisServer.Is(state.Kind)
                && await tenantMembers.IsMemberAsync(subjectId, id, token),
            ct);

    /// <summary>
    /// Mints a single-use recovery code that lets a member enrol a passkey at
    /// <c>POST /api/auth/passkey/recovery-mode/redeem</c> on the tenant's host.
    /// Returns 404 when the subject is not an active, non-system, non-demo member of the tenant, and
    /// 409 when the tenant is inactive.
    /// </summary>
    /// <remarks>
    /// The operator's way to recover any member, including one a member administrator may not
    /// recover (<see cref="Identity.MemberRecoveryController.IssueRecoveryCode"/>) and one who still
    /// holds a sign-in method on a device they have lost
    /// (<see cref="MemberRecoveryEligibility.AdmitsOperatorRecoveryAsync"/>).
    /// </remarks>
    [HttpPost("{id:guid}/members/{subjectId:guid}/recovery-code")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(LoginCode), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> IssueRecoveryCode(
        Guid id, Guid subjectId,
        [FromServices] INocturneDbContextFactory dbContextFactory,
        [FromServices] ILoginCodeService loginCodeService,
        [FromServices] ISubjectRepository subjects,
        [FromServices] MemberRecoveryEligibility eligibility,
        CancellationToken ct) =>
        IssueCodeAsync(
            id, subjectId, LoginCodePurpose.OperatorRecovery, dbContextFactory, loginCodeService,
            async token => await eligibility.AdmitsOperatorRecoveryAsync(
                id, await subjects.GetAsync(subjectId, token), token),
            ct);

    /// <summary>
    /// Marks the address a member holds as confirmed. For an operator that has its own evidence the
    /// person controls the inbox. Never sets or changes the address: it confirms only the one
    /// already on the account, and refuses with 409 when <see cref="AdminConfirmEmailRequest.Email"/>
    /// is not that address. Confirming an address already confirmed answers the same and keeps the
    /// first time.
    /// </summary>
    /// <remarks>
    /// The refusal never names the address the account holds. Returns 404 when the subject is not a
    /// live member of the tenant, whether or not they ever were one.
    /// </remarks>
    [HttpPost("{id:guid}/members/{subjectId:guid}/email-confirmation")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(EmailConfirmedDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ConfirmMemberEmail(
        Guid id, Guid subjectId,
        [FromBody] AdminConfirmEmailRequest request,
        [FromServices] ISubjectService subjectService,
        [FromServices] IAuthAuditService auditService,
        [FromServices] ITenantMemberService tenantMembers,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        if (!await tenantMembers.IsMemberAsync(subjectId, id, ct))
            return NotFound();

        var result = await subjectService.ConfirmEmailAsync(subjectId, request.Email);
        switch (result)
        {
            case EmailConfirmation.Confirmed confirmed:
                await auditService.LogAsync(
                    AuthAuditEventType.EmailConfirmedByOperator, subjectId, success: true,
                    ipAddress: HttpContext.GetClientAddress(),
                    userAgent: Request.Headers.UserAgent.ToString(),
                    actor: AuthAuditActor.From(HttpContext.GetAuthContext()),
                    tenantId: id);
                return Ok(new EmailConfirmedDto(confirmed.At));
            case EmailConfirmation.NotFound:
                return NotFound();
            case EmailConfirmation.Contended:
                return AddressContended();
            default:
                return EmailConflict(
                    nameof(EmailConfirmation.AddressMismatch), "The address named is not the address on this account.");
        }
    }

    /// <summary>
    /// Sets the address a member holds, confirmed, replacing any address on the account, confirmed or
    /// not. Only the instance key may call it: a confirmed address receives recovery links. For an
    /// operator that has proved the person controls the new inbox. Setting the address already held
    /// and confirmed answers the same and keeps the first time. Nocturne sends nothing to either
    /// address, so an operator that replaces an address tells the old one itself; nor is the write
    /// sent back on <see cref="Nocturne.API.Configuration.OperatorConfiguration.EmailConfirmedWebhookUrl"/>.
    /// </summary>
    /// <remarks>
    /// Returns 400 when <see cref="AdminSetEmailRequest.Email"/> is not one bare address (model
    /// validation, before the action runs), and 404 when the subject is not a live member of the
    /// tenant, whether or not they ever were one. 409 <c>RemoteAccount</c> when the account is another
    /// server's and cannot hold an address here, which asking again does not change, and 409
    /// <c>AddressContended</c> when its address changed twice while this ran, which asking again may
    /// get past. A write that changed the account is audited, with whether it replaced a confirmed
    /// address.
    /// </remarks>
    [HttpPut("{id:guid}/members/{subjectId:guid}/email")]
    [RequireInstanceKeyAuth]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(EmailConfirmedDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetMemberEmail(
        Guid id, Guid subjectId,
        [FromBody] AdminSetEmailRequest request,
        [FromServices] ISubjectService subjectService,
        [FromServices] IAuthAuditService auditService,
        [FromServices] ITenantMemberService tenantMembers,
        CancellationToken ct)
    {
        if (!await tenantMembers.IsMemberAsync(subjectId, id, ct))
            return NotFound();

        switch (await subjectService.SetEmailForOperatorAsync(subjectId, request.Email!))
        {
            case EmailConfirmation.Confirmed confirmed:
                if (confirmed.JustNow)
                    await auditService.LogAsync(
                        AuthAuditEventType.EmailSetByOperator, subjectId, success: true,
                        ipAddress: HttpContext.GetClientAddress(),
                        userAgent: Request.Headers.UserAgent.ToString(),
                        detailsJson: JsonSerializer.Serialize(new { replacedConfirmed = confirmed.ReplacedConfirmed }),
                        actor: AuthAuditActor.From(HttpContext.GetAuthContext()),
                        tenantId: id);
                return Ok(new EmailConfirmedDto(confirmed.At));
            case EmailConfirmation.NotFound:
                return NotFound();
            case EmailConfirmation.Contended:
                return AddressContended();
            case EmailConfirmation.RemoteAccount:
                return EmailConflict(
                    nameof(EmailConfirmation.RemoteAccount), "The account belongs to another server and holds no address here.");
            default:
                throw new UnreachableException("Replacing any address never answers a mismatch.");
        }
    }

    private ObjectResult AddressContended() => EmailConflict(
        "AddressContended", "The account's address changed while this ran. Ask again.");

    // An external client branches on the code.
    private ObjectResult EmailConflict(string code, string detail) => Problem(
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        title: "Conflict",
        extensions: new Dictionary<string, object?> { ["error"] = code });

    /// <param name="id">The tenant the member belongs to; the caller must own it.</param>
    /// <param name="subjectId">The member the code is issued for.</param>
    /// <param name="purpose">What the code may be redeemed for.</param>
    /// <param name="dbContextFactory">Opens the context pinned to the tenant that the code is written through.</param>
    /// <param name="loginCodeService">Issues the code.</param>
    /// <param name="mayIssueFor">Whether the subject is a live member of the tenant who qualifies for a code of <paramref name="purpose"/>; when not, it is refused with 404 whether or not the subject was ever a member.</param>
    /// <param name="ct">Cancels the operation.</param>
    private async Task<IActionResult> IssueCodeAsync(
        Guid id, Guid subjectId, LoginCodePurpose purpose,
        INocturneDbContextFactory dbContextFactory,
        ILoginCodeService loginCodeService,
        Func<CancellationToken, Task<bool>> mayIssueFor,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (!await IsCallerTenantOwnerAsync(id, ct))
            return Forbid();

        var tenant = await _tenantService.GetByIdAsync(id, ct);
        if (tenant is null)
            return NotFound();

        if (!await mayIssueFor(ct))
            return NotFound();

        if (!tenant.IsActive)
            return Problem(detail: "Tenant is not active", statusCode: 409, title: "Conflict");

        await using var dbContext = await dbContextFactory.CreateForTenantAsync(id, ct);

        var issued = await loginCodeService.IssueAsync(
            dbContext, subjectId, purpose,
            HttpContext.GetClientAddress(),
            Request.Headers.UserAgent.ToString(),
            AuthAuditActor.From(HttpContext.GetAuthContext()),
            ct);

        return Ok(issued);
    }

    /// <summary>
    /// Verifies the authenticated caller is a member of the specified tenant
    /// with the Owner role (has superuser permission).
    /// </summary>
    private async Task<bool> IsCallerTenantOwnerAsync(Guid tenantId, CancellationToken ct)
    {
        var authContext = HttpContext.GetAuthContext();

        // Instance-key / platform-admin callers bypass ownership checks —
        // they already passed [Authorize(Roles = "platform_admin")] and have
        // full admin permissions.
        if (authContext is { IsPlatformAdmin: true, AuthType: AuthType.InstanceKey })
            return true;

        if (authContext?.SubjectId is not { } subjectId)
            return false;

        return await _tenantService.IsOwnerAsync(tenantId, subjectId, ct);
    }

    /// <summary>
    /// The owner <see cref="IsCallerTenantOwnerAsync"/> let through, for a write to read again under its locks; null
    /// for the instance key. Full access in the direct reason is enough there, which is what the owner role gives.
    /// </summary>
    private CallerStanding? CallerAsOwner() =>
        HttpContext.GetAuthContext() is { SubjectId: { } subjectId, AuthType: not AuthType.InstanceKey }
            ? new CallerStanding(
                subjectId, HttpContext.Clock(),
                held => held.Direct?.EffectivePermissions.Contains(Scope.FullAccess) == true)
            : null;
}

/// <summary>
/// A tenant of the server. <c>CanManage</c> says whether the caller may read its members and change it: they own
/// it, or present the instance key.
/// </summary>
public record ListedTenantDto(
    Guid Id, string Slug, string DisplayName, bool IsActive, DateTime SysCreatedAt, bool CanManage);

public record CreateTenantRequest(string Slug, string DisplayName);
public record UpdateTenantRequest(string DisplayName, bool IsActive, bool? AllowAccessRequests = null);
public record AddMemberRequest(Guid SubjectId, List<Guid> RoleIds, List<string>? DirectPermissions = null);

public record ProvisionRequest(
    string Slug,
    string DisplayName,
    string OwnerUsername,
    string OwnerEmail,
    ProvisionCredentialData? Credential = null,
    ProvisionOidcIdentityData? OidcIdentity = null);

public record SubjectCredentialsDto(List<PasskeyCredentialDto> Passkeys, List<OidcIdentityDto> OidcIdentities);
public record PasskeyCredentialDto(Guid Id, string? DisplayName, DateTime CreatedAt);
public record OidcIdentityDto(Guid Id, string Provider, string? Email);
public record AdminConfirmEmailRequest(string Email);
/// <param name="Email">The address to store; one bare address, stored trimmed.</param>
public record AdminSetEmailRequest(
    [property: System.ComponentModel.DataAnnotations.Required]
    [property: Nocturne.API.Attributes.BareEmailAddress]
    [property: System.ComponentModel.DataAnnotations.StringLength(255)]
    string? Email);
public record EmailConfirmedDto(DateTime ConfirmedAt);
public record AdminAttachOidcRequest(Guid ProviderId, string OidcSubjectId, string Issuer, string? Email);

/// <summary>The codes <see cref="TenantController.AttachOidcIdentity"/> refuses a provider it cannot attach with.</summary>
public static class AdminOidcAttachProblemCodes
{
    /// <summary>The provider id names no provider.</summary>
    public const string UnknownProvider = "oidc_provider_unknown";

    /// <summary>The issuer is not the provider's.</summary>
    public const string IssuerMismatch = "oidc_issuer_mismatch";
}
