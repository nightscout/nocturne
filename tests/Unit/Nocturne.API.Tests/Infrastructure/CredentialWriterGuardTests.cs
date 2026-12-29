using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.AspNetCore.Mvc.Routing;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Authorization;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A session or access token outlives its subject's deactivation, and a session access token
/// outlives its session, by up to its lifetime, so a controller action that mints a credential or a
/// delegation refuses an inactive caller, and a session caller whose session has ended, with
/// <c>IsCallerInactiveAsync</c>: a credential is minted only for an active caller whose session is
/// live. The actions are found through <see cref="Writers"/> and <see cref="RowWriters"/>, the
/// methods and rows that create one, not by a list of actions: an action whose body, or a helper of
/// its controller it calls, reaches a writer must call <c>IsCallerInactiveAsync</c> or be in
/// <see cref="RefusedElsewhere"/> with the reason the caller's state does not matter.
/// <c>IsCallerInactiveAsync</c> reads the membership a tenant-resolved request carries and is false
/// on any other, so an action whose route is served without a tenant must call
/// <c>IsCallerSubjectInactiveAsync</c>, which reads the subject itself. Both judge the session the
/// same way.
/// </summary>
/// <remarks>
/// A writer creates a new credential or delegation; one that redeems or edits an existing one
/// (accepting an invite, activating a guest code, exchanging an authorization code or a refresh
/// token, changing a grant's scopes) is not listed, because the minting action it follows already
/// refused. A sign-in ceremony mints for the subject it proves, and is not listed. Enrolling or
/// replacing one of the caller's own sign-in factors (a passkey, an authenticator, recovery codes,
/// an identity provider link, a recovery email) is a writer, since the factor outlives the session
/// that enrolled it. Removing one is a writer too, since the factors that stay decide who signs in, and
/// so is creating a site, which makes the caller its owner. Each use is bound, however the receiver is reached or spelt, and a call through an
/// implementation is a call of the interface's method. A writer another type calls for the action (a
/// service) is seen only when that service's method is a writer itself. A call is not checked to come before
/// the write it guards.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CredentialWriterGuardTests
{
    private const string ControllersDirectory = "src/API/Nocturne.API/Controllers";
    private const string Refusal = "IsCallerInactiveAsync";
    private const string TenantlessRefusal = "IsCallerSubjectInactiveAsync";

    private const string Repositories = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/";
    private const string ApiServices = "src/API/Nocturne.API/Services/";

    /// <summary>The methods that create a credential or a delegation, written <c>Type.Method</c>.</summary>
    private static readonly string[] Writers =
    [
        "IDirectGrantService.CreateAsync",
        "IDirectGrantService.CreateNightscoutTokenAsync",
        "IOAuthGrantService.CreateOrUpdateGrantAsync",
        "IOAuthGrantRepository.CreateAsync",
        "IOAuthGrantRepository.AdoptLegacyCredentialAsync",
        "IOAuthGrantRepository.AdoptMadeCredentialAsync",
        "IOAuthGrantRepository.CreateMadeAsync",
        "IOAuthDeviceCodeService.CreateDeviceCodeAsync",
        "IOAuthDeviceCodeService.ApproveDeviceCodeAsync",
        "IOAuthTokenService.GenerateAuthorizationCodeAsync",
        "IOAuthTokenRepository.StoreAuthorizationCodeAsync",
        "IOAuthTokenRepository.StoreRefreshTokenAsync",
        "IOAuthTokenRepository.RedeemRefreshTokenAsync",
        "IOAuthTokenRepository.StoreDeviceCodeAsync",
        "IOAuthTokenRepository.ApproveDeviceCodeAsync",
        "IGuestLinkService.CreateGuestLinkAsync",
        "IMemberInviteService.CreateInviteAsync",
        "IMemberInviteRepository.CreateAsync",
        "IAlertInviteRepository.CreateAsync",
        "IShareLinkService.RotateAsync",
        "IShareLinkService.RevealAsync",
        "IDirectGrantService.KeepDeviceCredentialAsync",
        "IConnectorConfigurationService.SaveSecretsAsync",
        "IAuthorizationService.CreateSubjectAsync",
        "ITeamRepository.CreateInviteAsync",
        "ITeamRepository.CreateStaffInviteAsync",
        "ITeamRepository.CreateAccessLinkAsync",
        "IMembershipRequestService.ApproveRequestAsync",
        "IAccessRequestService.ApproveAsync",
        "ITenantCreationInviteService.CreateAsync",
        "ITenantCreationInviteService.CreateTenantAsync",
        "ILoginCodeService.IssueAsync",
        "ILoginCodeService.IssueJudgedAsync",
        "ILoginCodeService.IssueEmailedAsync",
        "TeamAccessService.ApproveAsync",
        "TeamAccessService.UpdateStaffAsync",
        "TeamAccessService.AddToGroupAsync",
        "TeamAccessService.SetStaffReachAsync",
        "ChatIdentityService.ClaimPendingLinkAsync",
        "ITenantService.AddMemberAsync",
        "ITenantService.ProvisionWithOwnerAsync",
        "ITenantService.ChangeMemberAsync",
        "ITenantMembershipRepository.AddMemberAsync",
        "ITenantMembershipRepository.SetDirectPermissionsAsync",
        "ITenantMembershipRepository.EditDirectPermissionsAsync",
        "ITenantMembershipRepository.SetLimitTo24HoursAsync",
        "TenantMembershipRepository.ReplaceRolesUnlessLastOwnerAsync",
        "ITenantRoleService.UpdateRoleAsync",
        "IAuthorizationService.UpdateRoleAsync",
        "IOAuthGrantService.UpdateOwnAppGrantAsync",
        "IShareLinkService.SetScopesAsync",
        "IShareLinkService.SwitchScopeAsync",
        "IShareLinkService.SetFullHistoryAsync",
        "IMigrationJobService.StartMigrationAsync",
        "IJwtService.GenerateAccessToken",
        "IPasskeyService.GenerateRegistrationOptionsAsync",
        "IPasskeyService.CompleteRegistrationAsync",
        // The module access-request/*, invite/*, tenant-invite/* and setup/owner/complete reach IPasskeyService
        // through; named here so those actions still read as minting.
        "PasskeyEnrolment.BeginAsync",
        "PasskeyEnrolment.CompleteAsync",
        "IRecoveryCodeService.GenerateCodesAsync",
        "ITotpService.GenerateSetupAsync",
        "ITotpService.CompleteSetupAsync",
        "IOidcAuthService.GenerateLinkAuthorizationUrlAsync",
        "IOidcAuthService.HandleLinkCallbackAsync",
        "AccountLinkService.SendEmailConfirmationAsync",
        "IPasskeyCredentialRepository.CreateAsync",
        "IPasskeyCredentialRepository.CreateForSetupOwnerAsync",
        "ITotpCredentialRepository.CreateAsync",
        "IRecoveryCodeRepository.ReplaceAsync",
        "ISubjectRepository.AddOidcIdentityAsync",
        "ISubjectRepository.AddSetupOwnerOidcIdentityAsync",
        "ISubjectRepository.TakeUnclaimedOidcIdentityAsync",
        "ISubjectService.SetEmailForOperatorAsync",
        "ISubjectService.ConfirmEmailAsync",
        "ISubjectService.AttachOidcIdentityAsync",
        "IOidcProviderService.CreateProviderAsync",
        "IOidcProviderService.UpdateProviderAsync",
        "IOidcProviderService.EnableProviderAsync",
        "ITotpService.RemoveCredentialAsync",
        "ISubjectService.TryRemovePasskeyCredentialAsync",
        "ISubjectService.TryRemoveOidcIdentityAsync",
        "ITenantService.CreateAsync",
    ];

    /// <summary>The types of <see cref="Writers"/> by method name.</summary>
    private static readonly ILookup<string, string> WriterTypes =
        Writers.Select(writer => writer.Split('.')).ToLookup(parts => parts[1], parts => parts[0]);

    /// <summary>The dev-only snapshot import, tenant seed and recovery trigger, which write rows of their own.</summary>
    private const string DevOnlyWrites = "src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs";

    /// <summary>
    /// The rows that hold a credential or a delegation, each with the only files that construct one.
    /// A controller action that constructs one is a writer; a file not listed that constructs one
    /// is a writer this guard does not know, to be added to <see cref="Writers"/> and listed here.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string[]> RowWriters =
        new Dictionary<string, string[]>
        {
            ["OAuthGrantEntity"] =
            [
                "src/Infrastructure/Nocturne.Infrastructure.Data/Entities/OAuthGrantEntity.cs",
                Repositories + "OAuthGrantRepository.cs",
            ],
            ["OAuthAuthorizationCodeEntity"] = [Repositories + "OAuthTokenRepository.cs"],
            ["OAuthRefreshTokenEntity"] = [Repositories + "OAuthTokenRepository.cs"],
            ["OAuthDeviceCodeEntity"] = [Repositories + "OAuthTokenRepository.cs"],
            ["MemberInviteEntity"] = [Repositories + "MemberInviteRepository.cs"],
            ["TeamInviteEntity"] = [Repositories + "TeamRepository.cs"],
            ["TeamAccessLinkEntity"] = [Repositories + "TeamRepository.Access.cs"],
            ["TenantCreationInviteEntity"] = [Repositories + "TenantCreationInviteRepository.cs"],
            ["LoginCodeEntity"] = [ApiServices + "Auth/LoginCodeService.cs"],
            ["AlertInviteEntity"] = [Repositories + "AlertInviteRepository.cs"],
            ["ChatIdentityDirectoryEntry"] = [ApiServices + "Chat/ChatIdentityDirectoryService.cs"],
            ["TenantMemberEntity"] =
            [
                "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DeviceSubjectFilter.cs",
                "src/Infrastructure/Nocturne.Infrastructure.Data/Services/MembershipReasons.cs",
                Repositories + "TenantMembershipRepository.cs",
                DevOnlyWrites,
            ],
            ["TenantMemberRoleEntity"] =
            [
                "src/Infrastructure/Nocturne.Infrastructure.Data/Services/MembershipReasons.cs",
                Repositories + "TenantMembershipRepository.cs",
            ],
            ["TeamTenantAccessEntity"] = [Repositories + "TeamRepository.Access.cs"],
            ["PasskeyCredentialEntity"] = [Repositories + "PasskeyCredentialRepository.cs", DevOnlyWrites],
            ["TotpCredentialEntity"] = [Repositories + "TotpCredentialRepository.cs"],
            ["RecoveryCodeEntity"] = [Repositories + "RecoveryCodeRepository.cs"],
            ["SubjectOidcIdentityEntity"] = [Repositories + "SubjectRepository.cs"],
        };

    /// <summary>
    /// Actions that reach a writer without calling the refusal, keyed <c>Controller.Action</c>, with
    /// the reason neither the caller's subject nor its session matters. A gate that reads only the
    /// subject (a role, a standing) is not such a reason: it does not see an ended session.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> RefusedElsewhere =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OAuthController.DeviceAuthorization"] =
                "an anonymous client's request mints a pending code that holds nothing until DeviceApprove, which calls the refusal",
            ["GlookoXtConnectController.Complete"] = "saves with no saver, so it adopts no Nightscout secret",
            ["DevAdminController.AddMember"] = DevOnlyGate,
            ["DevAdminController.SeedTenant"] = DevOnlyGate,
            ["DevAdminController.EnterRecoveryMode"] = DevOnlyGate,
            ["DevAdminController.ImportSnapshot"] = DevOnlyGate,
            ["DevAdminController.ImportScopedSnapshot"] = DevOnlyGate,
            ["SetupController.OwnerOptions"] = FirstRunGate,
            ["SetupController.OwnerComplete"] = FirstRunGate,
            ["SetupController.OwnerOidc"] = FirstRunGate,
            ["PasskeyController.AccessRequestOptions"] = RedeemedEnrolment,
            ["PasskeyController.AccessRequestComplete"] = RedeemedEnrolment,
            ["PasskeyController.InviteOptions"] = RedeemedEnrolment,
            ["PasskeyController.InviteComplete"] = RedeemedEnrolment,
            ["PasskeyController.TenantInviteOptions"] = RedeemedEnrolment,
            ["PasskeyController.TenantInviteComplete"] = RedeemedEnrolment,
            ["MemberInviteController.StepDown"] = "it only narrows the caller's own roles to caretaker and gives nothing",
            ["TenantController.SetMemberEmail"] = InstanceKeyOnly,
        };

    private const string DevOnlyGate =
        "it lives in the .DevOnly namespace, which is dropped from controller discovery outside Development";

    private const string InstanceKeyOnly =
        "only the operator's instance key may call it, which belongs to no subject and no session";

    private const string FirstRunGate =
        "it makes the instance's first owner and refuses once the instance has one; the caller is an anonymous visitor with no earlier subject to deactivate and no session to end";

    private const string RedeemedEnrolment =
        "it enrols the subject the access request, invite or creation link it redeems names, and never reads the caller's credentials, so no session of the caller takes part";

    /// <summary>What reads the request's caller, none of which a <see cref="RedeemedEnrolment"/> action makes.</summary>
    private static readonly string[] CallerReads =
        ["GetAuthContext", "GetSubjectId", "GetSubjectIdString", "GetLegacyAuthContext", "ResolveRegistrationSubjectAsync"];

    private const string OwnerExistsCheck = "TenantHasCredentialedMemberAsync";

    private const string SetupRoutePrefix = "/api/v4/setup/";

    private static readonly IReadOnlyList<MintingAction> Actions =
        RepoSources.Under(ControllersDirectory).SelectMany(file => ActionsIn(RepoCompilation.Under("src"), file.Tree)).ToList();

    private static IEnumerable<MintingAction> Minting => Actions.Where(a => a.Reached.Count > 0);

    private static IEnumerable<MintingAction> Required => Minting.Where(a => !RefusedElsewhere.ContainsKey(a.Key));

    [Fact]
    public void EveryActionThatMintsACredentialRefusesACallerWhoseSubjectIsInactiveOrWhoseSessionEnded()
    {
        var unguarded = Required
            .Select(a => (Action: a, Tenantless: TenantlessRequests(a).ToList()))
            .Where(a => IsUnguarded(a.Action, a.Tenantless.Count > 0))
            .Select(a => $"{a.Action.Key} (reaches {string.Join(", ", a.Action.Reached)}) needs "
                + (a.Tenantless.Count > 0 ? $"{TenantlessRefusal}: {string.Join(", ", a.Tenantless)}" : Refusal))
            .ToList();

        unguarded.Should().BeEmpty(
            "a deactivated subject's session, and a session access token after its session ended, still "
            + "authenticate, so an action that mints from one refuses that caller first: with "
            + "HttpContext.IsCallerInactiveAsync, which reads the membership a tenant-resolved request carries, "
            + "or with HttpContext.IsCallerSubjectInactiveAsync where the route is served without a tenant and "
            + "IsCallerInactiveAsync is always false. Or name it in RefusedElsewhere with the reason neither the "
            + "caller's subject nor its session matters. Unguarded:\n  "
            + string.Join("\n  ", unguarded));
    }

    [Fact]
    public void EveryNameTheGuardReadsIsBound() =>
        Actions.SelectMany(a => a.Unbound).Distinct().Should().BeEmpty("an action whose call does not bind may mint, or may not refuse");

    [Theory]
    [InlineData("class C { [HttpPost] public object A(Missing m) => m.GenerateAccessToken(); }")]
    [InlineData("class C { [HttpPost] public object A(Missing m) => m.GetAuthContext(); }")]
    public void ANameTheGuardCannotBindIsReported(string source) => ActionsIn(source).Single().Unbound.Should().ContainSingle();

    [Fact]
    public void EveryRefusedElsewhereEntryStillMintsWithoutTheRefusal()
    {
        var byKey = Minting.ToLookup(a => a.Key);

        foreach (var (key, reason) in RefusedElsewhere)
        {
            byKey[key].Should().NotBeEmpty("{0} (\"{1}\") no longer reaches a writer: drop the entry", key, reason);
            byKey[key].Should().OnlyContain(
                a => a.Refusals.Count == 0, "{0} now calls the refusal: drop the entry", key);
        }
    }

    [Fact]
    public void EveryDevOnlyEntryLivesInTheDevOnlyNamespace()
    {
        var elsewhere = RefusedElsewhere
            .Where(entry => entry.Value == DevOnlyGate)
            .Select(entry => entry.Key)
            .Where(key => !Minting.Any(a => a.Key == key && a.Namespace.EndsWith(".DevOnly", StringComparison.Ordinal)))
            .ToList();

        elsewhere.Should().BeEmpty("the reason holds only for a controller in the .DevOnly namespace");
    }

    [Fact]
    public void EveryInstanceKeyOnlyEntryRefusesEveryOtherCredential()
    {
        var entries = RefusedElsewhere.Where(entry => entry.Value == InstanceKeyOnly).Select(entry => entry.Key).ToList();
        var minting = Minting.ToLookup(a => a.Key);

        var unpinned = entries
            .Where(key => !minting[key].Any() || minting[key].Any(action => !RequiresInstanceKey(action)))
            .ToList();

        entries.Should().NotBeEmpty();
        unpinned.Should().BeEmpty(
            "the reason holds only for an action that carries RequireInstanceKeyAuth, on itself or its controller");
    }

    [Fact]
    public void EveryFirstRunEntryRefusesOnceTheInstanceHasAnOwner()
    {
        var entries = RefusedElsewhere.Where(entry => entry.Value == FirstRunGate).Select(entry => entry.Key).ToList();
        var minting = Minting.ToLookup(a => a.Key);

        var unpinned = entries
            .Where(key => !key.StartsWith("SetupController.", StringComparison.Ordinal)
                || !minting[key].Any()
                || minting[key].Any(a => !a.Invoked.Contains(OwnerExistsCheck)
                    || TenantlessRequests(a, anyRoute: true).Any(request => !request.Contains(SetupRoutePrefix, StringComparison.Ordinal))))
            .ToList();

        entries.Should().NotBeEmpty();
        unpinned.Should().BeEmpty(
            "the reason holds only for a SetupController action under {0} that reaches {1}, the check that "
            + "refuses once the instance has an owner", SetupRoutePrefix, OwnerExistsCheck);
    }

    [Fact]
    public void EveryRedeemedEnrolmentEntryNeverReadsTheCaller()
    {
        var entries = RefusedElsewhere.Where(entry => entry.Value == RedeemedEnrolment).Select(entry => entry.Key).ToList();
        var minting = Minting.ToLookup(a => a.Key);

        var readers = entries
            .Where(key => !minting[key].Any() || minting[key].Any(a => a.Invoked.Intersect(CallerReads).Any()))
            .ToList();

        entries.Should().NotBeEmpty();
        readers.Should().BeEmpty(
            "the reason holds only for an action that reads none of {0}: one that does acts for a caller, "
            + "whose session has to be live", string.Join(", ", CallerReads));
    }

    /// <summary>The type names in <see cref="Writers"/> say which type is meant only while one type in the source has the name.</summary>
    [Fact]
    public void EveryWriterIsDeclaredOnce()
    {
        var src = RepoCompilation.Under("src");
        var ambiguous = Writers
            .Select(writer => (Writer: writer, Parts: writer.Split('.')))
            .Where(writer => src.GetSymbolsWithName(writer.Parts[0], SymbolFilter.Type).OfType<INamedTypeSymbol>().ToList() is not [var type]
                || !type.AllInterfaces.Prepend(type).Any(declaring => declaring.GetMembers(writer.Parts[1]).Any(member => member is IMethodSymbol)))
            .Select(writer => writer.Writer);

        ambiguous.Should().BeEmpty("a renamed writer would leave the guard matching nothing");
    }

    [Fact]
    public void EveryCredentialRowIsBuiltByANamedWriter()
    {
        var built = RepoCompilation.ScanSrc((compilation, source) =>
        {
            var creations = compilation.Creations(source.Tree);
            return new(
                [.. creations.Select(creation => RowName(creation.Type)).OfType<string>().Select(name => $"{name} in {source.Path}").Distinct()],
                [.. creations.Where(creation => creation.Type is null).Select(creation => $"{source.Path}: {EnclosingMember.Of(creation.Node)}")]);
        });

        built.Unbound.Should().BeEmpty("a creation the scan cannot bind may build a credential's row");
        built.Members.Should().BeEquivalentTo(
            RowWriters.SelectMany(row => row.Value.Select(path => $"{row.Key} in {path}")),
            "a row built anywhere else is a writer Writers does not name, and a file listed that no longer "
            + "builds one would silently cover a future writer there");
    }

    [Fact]
    public void TheDiscoveryFindsTheMintingActions()
    {
        Actions.Should().Contain(a => a.Type == "DirectGrantController" && a.Name == "Create" && a.Refusals.Contains(Refusal));

        Minting.Select(a => a.Key).Should().Contain(
        [
            "AlertInvitesController.CreateInvite",
            "ConfigurationController.SaveSecrets",
            "GuestLinkController.CreateGuestLink",
            "MemberRecoveryController.IssueRecoveryCode",
            "ShareLinkController.RotateShareLink",
            "ChatIdentityController.ClaimLink",
            "MemberInviteController.UpdateMember",
            "MemberInviteController.SetMemberRoles",
            "OAuthController.UpdateGrant",
            "MigrationController.StartMigration",
            "CareLinkConnectController.DesktopToken",
            "PlatformAccessController.Access",
            "TenantDirectGrantController.Create",
            "TenantController.IssueLoginCode",
            "PasskeyController.RegisterOptions",
            "PasskeyController.RegisterComplete",
            "PasskeyController.RegenerateRecoveryCodes",
            "TotpController.Setup",
            "TotpController.VerifySetup",
            "OidcController.Link",
            "OidcController.LinkCallback",
            "RecoveryEmailController.SetRecoveryEmail",
            "EmailConfirmationController.Send",
        ]);

        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/teams/{teamId}/invites", "POST")
            .Should().BeTrue("the tenantless check has to be able to see a path it must refuse");
    }

    private const string Usings = """
        global using Microsoft.AspNetCore.Mvc;
        global using Nocturne.API.Controllers;
        global using Nocturne.API.Extensions;
        global using Nocturne.API.Services.Auth;
        global using Nocturne.Core.Contracts.Auth;
        global using Nocturne.Infrastructure.Data.Entities;
        """;

    [Theory]
    [InlineData("class C { IDirectGrantService _g = null!; [HttpPost] public object A() => _g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C(IDirectGrantService g) { [HttpPost] public object A() => g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IDirectGrantService G { get; } = null!; [HttpPost] public object A() => this.G.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { [HttpPost] public object A([FromServices] IDirectGrantService g) => g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IDirectGrantService? _g = null; [HttpPost] public object? A() => _g?.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IServiceProvider p = null!; [HttpPost] public object A() => p.GetRequiredService<IDirectGrantService>().CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IServiceProvider p = null!; [HttpPost] public object A() { var g = p.GetRequiredService<IDirectGrantService>(); return g.CreateAsync(); } }", "IDirectGrantService.CreateAsync")]
    [InlineData("class Holder { public IDirectGrantService G = null!; } class C { Holder _h = null!; [HttpPost] public object A() => _h.G.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("using G = Nocturne.API.Services.Auth.IDirectGrantService;\nclass C { G _g = null!; [HttpPost] public object A() => _g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("using Post = Microsoft.AspNetCore.Mvc.HttpPostAttribute;\nclass C { IDirectGrantService _g = null!; [Post] public object A() => _g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IOAuthDeviceCodeService _d = null!; [HttpPost] public object A() { var r = _d.CreateDeviceCodeAsync(); return r; } }", "IOAuthDeviceCodeService.CreateDeviceCodeAsync")]
    [InlineData("class C { IDirectGrantService _g = null!; [HttpPost] public object A() => Mint(); object Mint() => _g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IDirectGrantService _g = null!; [HttpPost] public object A() => this.Mint(); object Mint() => _g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IDirectGrantService _g = null!; [HttpPost] public object A() => (Func<object>)Mint; object Mint() => _g.CreateAsync(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class Base { protected IDirectGrantService _g = null!; protected object Mint() => _g.CreateAsync(); } class C : Base { [HttpPost] public object A() => Mint(); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IDirectGrantService _g = null!; [HttpPost] public object A() => (Func<object>)(() => _g.CreateAsync()); }", "IDirectGrantService.CreateAsync")]
    [InlineData("class C { IJwtService _j = null!; [HttpPost] public object A() => _j.GenerateAccessToken(null!, [], []); }", "IJwtService.GenerateAccessToken")]
    [InlineData("class C { JwtService _j = null!; [HttpGet] public object A() => _j.GenerateAccessToken(null!, [], []); }", "IJwtService.GenerateAccessToken")]
    [InlineData("class C { [HttpPost] public object A() => new AlertInviteEntity(); }", "AlertInviteEntity")]
    [InlineData("class C { [HttpPost] public AlertInviteEntity A() => new(); }", "AlertInviteEntity")]
    [InlineData("using Row = Nocturne.Infrastructure.Data.Entities.TotpCredentialEntity;\nclass C { [HttpPost] public object A() => new Row(); }", "TotpCredentialEntity")]
    [InlineData("class C { IPasskeyCredentialRepository _p = null!; [HttpPost] public object A() => _p.CreateAsync(); }", "IPasskeyCredentialRepository.CreateAsync")]
    [InlineData("class C(ISubjectRepository subjects) { [HttpPost] public object A() => subjects.AddOidcIdentityAsync(); }", "ISubjectRepository.AddOidcIdentityAsync")]
    [InlineData("class C { PasskeyEnrolment _e = null!; [HttpPost] public object A() => _e.CompleteAsync<int>(); }", "PasskeyEnrolment.CompleteAsync")]
    [InlineData("class C { IPasskeyCredentialRepository _p = null!; [HttpDelete] public object A() => _p.RemoveAsync(); }", "")]
    [InlineData("class C { IDirectGrantService _g = null!; [HttpPost] public object A() => _g.RevokeAsync(); }", "")]
    [InlineData("class Factory { public object CreateAsync() => 1; } class C { Factory _f = null!; [HttpPost] public object A() => _f.CreateAsync(); }", "")]
    [InlineData("class C { IJwtService _j = null!; [HttpPost] public object A() => _j.ValidateAccessToken(\"t\"); }", "")]
    [InlineData("class C { IDirectGrantService _g = null!; public object A() => _g.CreateAsync(); }", "")]
    public void FindsTheWritersAnActionReaches(string source, string expected) =>
        string.Join(", ", ActionsIn(source).SelectMany(a => a.Reached)).Should().Be(expected);

    [Theory]
    [InlineData("class C : ControllerBase { [HttpPost] public async Task A(CancellationToken ct) { if (await HttpContext.IsCallerInactiveAsync(ct)) return; } }", "IsCallerInactiveAsync")]
    [InlineData("class C : ControllerBase { [HttpPost] public async Task A(bool adopts, CancellationToken ct) { if (adopts && await HttpContext.IsCallerInactiveAsync(ct)) return; } }", "IsCallerInactiveAsync")]
    [InlineData("class C : ControllerBase { [HttpPost] public async Task A() { if (await Guard()) return; } Task<bool> Guard() => HttpContext.IsCallerInactiveAsync(default); }", "IsCallerInactiveAsync")]
    [InlineData("using static Nocturne.API.Extensions.HttpContextExtensions;\nclass C : ControllerBase { [HttpPost] public async Task A() { if (await HttpContext.IsCallerInactiveAsync(default)) return; } }", "IsCallerInactiveAsync")]
    [InlineData("class C : ControllerBase { [HttpPost] public async Task A() { if (await IsCallerInactiveAsync()) return; } Task<bool> IsCallerInactiveAsync() => Task.FromResult(false); }", "")]
    [InlineData("class C : ControllerBase { [HttpPost] public async Task A(CancellationToken ct) { if (await HttpContext.IsCallerSubjectInactiveAsync(ct)) return; } }", "IsCallerSubjectInactiveAsync")]
    [InlineData("class C : ControllerBase { [HttpPost] public async Task A() { } Task<bool> Unused() => HttpContext.IsCallerInactiveAsync(default); }", "")]
    [InlineData("class C { [HttpPost] public object A() => nameof(HttpContextExtensions.IsCallerInactiveAsync); }", "")]
    [InlineData("class C { [HttpPost] public async Task A() { var inactive = false; } }", "")]
    public void FindsTheRefusal(string source, string expected) =>
        string.Join(", ", ActionsIn(source).Single().Refusals).Should().Be(expected);

    private static List<MintingAction> ActionsIn(string source)
    {
        var file = new SourceFile("C.cs", source);
        return ActionsIn(RepoCompilation.BesideTheApi(file, Usings), file.Tree);
    }

    [Theory]
    [InlineData(false, "IsCallerInactiveAsync", false)]
    [InlineData(false, "IsCallerSubjectInactiveAsync", true)]
    [InlineData(false, "", true)]
    [InlineData(true, "IsCallerSubjectInactiveAsync", false)]
    [InlineData(true, "IsCallerInactiveAsync", true)]
    [InlineData(true, "", true)]
    public void AnActionNeedsTheRefusalItsRouteCanSee(bool tenantless, string calls, bool unguarded)
    {
        var action = new MintingAction(
            "N", "C", "A", ["IDirectGrantService.CreateAsync"], calls.Length == 0 ? [] : [calls], []);

        IsUnguarded(action, tenantless).Should().Be(unguarded);
    }

    private static bool RequiresInstanceKey(MintingAction action)
    {
        var controller = ControllerActionReflection.GetControllers()
            .Single(type => type.FullName == $"{action.Namespace}.{action.Type}");
        return controller.IsDefined(typeof(RequireInstanceKeyAuthAttribute), inherit: false)
            || ControllerActionReflection.GetActionMethods(controller)
                .Where(method => method.Name == action.Name)
                .All(method => method.IsDefined(typeof(RequireInstanceKeyAuthAttribute), inherit: false));
    }

    private static bool IsUnguarded(MintingAction action, bool tenantless) =>
        !action.Refusals.Contains(tenantless ? TenantlessRefusal : Refusal);

    private static IEnumerable<string> TenantlessRequests(MintingAction action, bool anyRoute = false)
    {
        var controller = ControllerActionReflection.GetControllers()
            .SingleOrDefault(type => type.FullName == $"{action.Namespace}.{action.Type}");
        controller.Should().NotBeNull("{0} is a public controller the route reflection can see", action.Key);

        return ControllerActionReflection.GetActionMethods(controller!)
            .Where(method => method.Name == action.Name)
            .SelectMany(method => ControllerActionReflection.GetRoutes(controller!, method)
                .SelectMany(route => ControllerActionReflection.GetHttpMethods(method)
                    .Where(verb => anyRoute || TenantResolutionMiddleware.IsTenantlessAllowed(route, verb))
                    .Select(verb => $"{verb} {route}")));
    }

    private static List<MintingAction> ActionsIn(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var found = new List<MintingAction>();

        foreach (var action in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(action) is not { DeclaredAccessibility: Accessibility.Public } method
                || !method.GetAttributes().Any(attribute => attribute.AttributeClass.IsOrDerivesFrom(typeof(HttpMethodAttribute).FullName!)))
                continue;

            var bodies = Reach(compilation, method);
            var used = bodies.SelectMany(body => Uses(compilation, body)).ToList();
            found.Add(new MintingAction(
                method.ContainingNamespace.IsGlobalNamespace ? "" : method.ContainingNamespace.ToDisplayString(),
                method.ContainingType.Name,
                method.Name,
                [.. used.Select(WriterOf).OfType<string>().Distinct().Order(StringComparer.Ordinal)],
                [.. bodies.SelectMany(body => Calls(compilation, body))
                    .Where(called => called.Name is not (Refusal or TenantlessRefusal) || called.IsMember(typeof(HttpContextExtensions), called.Name))
                    .Select(called => called.Name)
                    .Distinct()
                    .Order(StringComparer.Ordinal)],
                [.. bodies.SelectMany(body => Unbound(compilation, body)).Distinct()]));
        }

        return found;
    }

    /// <summary>
    /// The bodies of the action and of every method and property of its class, or a base class, that it uses,
    /// however deep.
    /// </summary>
    private static List<SyntaxNode> Reach(CSharpCompilation compilation, IMethodSymbol action)
    {
        var reached = new List<SyntaxNode>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<ISymbol>([action]);

        while (pending.TryDequeue(out var member))
        {
            if (!seen.Add(member))
                continue;

            foreach (var body in member.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()))
            {
                reached.Add(body);
                foreach (var used in Uses(compilation, body))
                {
                    if (used is IMethodSymbol or IPropertySymbol && IsOwn(action.ContainingType, used.ContainingType))
                        pending.Enqueue(used.OriginalDefinition);
                }
            }
        }

        return reached;
    }

    private static bool IsOwn(INamedTypeSymbol controller, INamedTypeSymbol? declaring)
    {
        for (var type = controller; type is not null; type = type.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, declaring?.OriginalDefinition))
                return true;
        }

        return false;
    }

    /// <summary>The members a body names, and the constructors of what it creates.</summary>
    private static IEnumerable<ISymbol> Uses(CSharpCompilation compilation, SyntaxNode body)
    {
        var model = compilation.GetSemanticModel(body.SyntaxTree);
        return body.DescendantNodes()
            .Where(node => node is SimpleNameSyntax or BaseObjectCreationExpressionSyntax)
            .Select(model.BoundLoosely)
            .OfType<ISymbol>()
            .Where(symbol => symbol.ContainingType is not null);
    }

    /// <summary>The methods a body calls. One it only names, in <c>nameof</c> or as a method group, runs nothing there.</summary>
    private static IEnumerable<IMethodSymbol> Calls(CSharpCompilation compilation, SyntaxNode body)
    {
        var model = compilation.GetSemanticModel(body.SyntaxTree);
        return body.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(model.BoundLoosely).OfType<IMethodSymbol>();
    }

    /// <summary>The names in a body spelt as a writer, a refusal or a read of the caller that the model cannot bind to one method or its overloads.</summary>
    private static IEnumerable<string> Unbound(CSharpCompilation compilation, SyntaxNode body)
    {
        var model = compilation.GetSemanticModel(body.SyntaxTree);
        return body.DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(name => WriterTypes.Contains(name.Identifier.ValueText)
                || name.Identifier.ValueText is Refusal or TenantlessRefusal or OwnerExistsCheck
                || CallerReads.Contains(name.Identifier.ValueText))
            .Where(name => model.BoundLoosely(name) is null)
            .Select(name => $"{body.SyntaxTree.FilePath}: {EnclosingMember.Of(name)}: {name}");
    }

    /// <summary>The writer or the row a use is: a method of a listed type, or of a type that implements it.</summary>
    private static string? WriterOf(ISymbol used) => used switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } constructor => RowName(constructor.ContainingType),
        IMethodSymbol method => WriterTypes[method.Name]
            .Where(type => method.ContainingType.AllInterfaces.Prepend(method.ContainingType).Any(candidate => candidate.Name == type && IsNocturne(candidate)))
            .Select(type => $"{type}.{method.Name}")
            .FirstOrDefault(),
        _ => null,
    };

    private static string? RowName(INamedTypeSymbol? created) =>
        created is not null && RowWriters.ContainsKey(created.Name) && IsNocturne(created) ? created.Name : null;

    private static bool IsNocturne(INamedTypeSymbol type) =>
        type.ContainingNamespace.ToDisplayString().StartsWith("Nocturne.", StringComparison.Ordinal);

    /// <summary>A controller action, the writers it reaches and whether it calls the refusal.</summary>
    private sealed record MintingAction(
        string Namespace, string Type, string Name, IReadOnlyList<string> Reached, IReadOnlyList<string> Invoked,
        IReadOnlyList<string> Unbound)
    {
        public string Key => $"{Type}.{Name}";

        public IReadOnlyList<string> Refusals => [.. Invoked.Where(name => name is Refusal or TenantlessRefusal)];
    }
}
