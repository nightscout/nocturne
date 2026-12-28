using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A first-party session is an access token of the session shape and the <c>refresh_tokens</c> row
/// that renews it. <see cref="ISessionService.IssueSessionAsync"/> makes both, and a person's sign-in
/// reaches it only through <c>SignInCompletion</c>, which runs admission, the second-factor gate,
/// last-login and the <see cref="AuthAuditEventType.Login"/> row around it. The members below are the
/// only others allowed to issue one, each with its reason. The other lists pin the code the handoff
/// redeems, who holds the store of rows, and every other way a session's row or token can be made, so
/// the first list cannot be stepped around. A new member is added deliberately or not at all.
/// </summary>
/// <remarks>
/// Each use is bound, so an alias, a <c>using static</c>, a target-typed <c>new(...)</c> and a <c>with</c> copy
/// count. Not seen: a <c>refresh_tokens</c> write <see cref="EntityWrites"/> does not see, or a revocation cleared
/// with a value not written as <c>null</c> or <c>default</c>. An allowlist key names a member, not an
/// overload, so a new overload of a listed member shares its entry.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class SessionIssueAllowlistTests
{
    private const string Api = "src/API/Nocturne.API/";
    private const string Repositories = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/";

    private const string DevOnly =
        "dev-only: a .DevOnly controller is registered only when DevOnlyEndpoints.AreEnabled, in Development or "
        + "with NOCTURNE_ENABLE_DEV_ONLY_ENDPOINTS=true for the end-to-end suite";

    private const string DemoMember =
        "the demo tenant's shared demo member (DemoTenantService.FindDemoMemberSubjectIdAsync), only on a tenant "
        + "whose IsDemo flag is set";

    private static readonly AllowlistFence Issuers = new(
        "IssueSessionAsync starts a session; a person's sign-in goes through SignInCompletion",
        new Dictionary<string, string>
        {
            [Api + "Services/Auth/SignInCompletion.cs: SignInCompletion.CompleteAsync"] =
                "every sign-in a person makes, after the method's proof, admission and the second-factor gate",
            [Api + "Controllers/Authentication/LoginHandoffController.cs: LoginHandoffController.ExchangeLoginCode"] =
                "redeems a single-use Login code a platform admin minted for a member of this host's tenant "
                + "(TenantController.IssueLoginCode, the one mint LoginCodes pins), while the member is still a live "
                + "member; the session carries the code, so it reads as handed off and is not an interactive session",
            [Api + "Controllers/V4/Demo/DemoSessionController.cs: DemoSessionController.CreateSession"] =
                DemoMember + ", never on a share host",
            [Api + "Services/Docs/ScalarAuthProvider.cs: ScalarAuthProvider.GetDemoBearerTokenAsync"] =
                DemoMember + " that also allows public docs: the access token the API docs page sends",
            [Api + "Controllers/V4/DevOnly/DevAuthController.cs: DevAuthController.IssueSessionAsync"] = DevOnly,
            [Api + "Controllers/V4/DevOnly/DevAuthController.cs: DevAuthController.Login"] =
                DevOnly + "; calls the controller's own IssueSessionAsync",
            [Api + "Controllers/V4/DevOnly/DevAuthController.cs: DevAuthController.LoginJson"] =
                DevOnly + "; calls the controller's own IssueSessionAsync",
            [Api + "Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.SeedTenant"] = DevOnly,
        },
        AllowlistFence.Using(
            [nameof(ISessionService.IssueSessionAsync)],
            symbol => symbol.IsMemberOrImplementation(typeof(ISessionService), nameof(ISessionService.IssueSessionAsync))
                || symbol.IsMember(typeof(DevAuthController), nameof(ISessionService.IssueSessionAsync))));

    /// <summary>
    /// The members that name <see cref="LoginCodePurpose.Login"/>: a code of that purpose is what the
    /// handoff redeems for a session, so its mint is the handoff's proof.
    /// </summary>
    /// <remarks>
    /// The purpose is the enum's zero value, so a code minted with <c>default</c> or a purpose passed
    /// through from elsewhere is not seen; the entity requires a purpose, so one built without naming it
    /// does not compile. The one row writer, <c>LoginCodeService</c>, is pinned by
    /// <see cref="CredentialWriterGuardTests"/>.
    /// </remarks>
    private static readonly AllowlistFence LoginCodes = new(
        "a Login code is redeemed at the handoff for a session; only a platform admin mints one",
        new Dictionary<string, string>
        {
            [Api + "Controllers/V4/PlatformAdmin/TenantController.cs: TenantController.IssueLoginCode"] =
                "the mint: a platform admin (TenantController is platform_admin only), for an active member of the "
                + "tenant",
            [Api + "Controllers/Authentication/LoginHandoffController.cs: LoginHandoffController.ExchangeLoginCode"] =
                "the redeem, on the code's own tenant host, for a member still live there",
            [Api + "Services/Auth/LoginCodeService.cs: LoginCodeService.SupersededBy"] =
                "reads the purpose: a Login code voids no other code",
            [Api + "Services/Auth/LoginCodeService.cs: LoginCodeService.UsableByItsSubject"] =
                "reads the purpose: a Login code redeems only while its subject is active",
            [Repositories + "SubjectRepository.cs: SubjectRepository.SetupOwnerRefusedCodePurposes"] =
                "reads the purpose: a subject holding a live Login code is not adopted as the setup owner",
        },
        AllowlistFence.Using(typeof(LoginCodePurpose), nameof(LoginCodePurpose.Login)));

    /// <summary>
    /// The members that name the store of <c>refresh_tokens</c> rows. The implementation, which names the
    /// store only in its base list, is not a holder.
    /// </summary>
    private static readonly AllowlistFence TokenStoreHolders = new(
        "the refresh_tokens store is held only by the session services and the readers listed",
        new Dictionary<string, string>
        {
            ["src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/ServiceCollectionExtensions.cs: "
                + "ServiceCollectionExtensions.AddNotificationAndEventRepositories"] = "registers the store",
            [Api + "Services/Auth/RefreshTokenService.cs: RefreshTokenService._repository"] = RefreshService,
            [Api + "Services/Auth/RefreshTokenService.cs: RefreshTokenService.RefreshTokenService"] = RefreshService,
            [Api + "Services/Auth/RefreshTokenCleanupJob.cs: RefreshTokenCleanupJob.RunAsync"] =
                "deletes, or clears the client details of, rows that expired longer ago than the job's retention "
                + "(PruneExpiredAsync, ClearExpiredClientDetailsAsync)",
            [Api + "Services/Demo/DemoTenantService.cs: DemoTenantService._sessions"] = DemoReset,
            [Api + "Services/Demo/DemoTenantService.cs: DemoTenantService.DemoTenantService"] = DemoReset,
            [Api + "Hubs/HubCredentialVerifier.cs: HubCredentialVerifier.HasSessionAsync"] =
                "reads only: whether a hub login's session still has a live row (HasLiveSessionAsync)",
            [Api + "Middleware/Handlers/PlatformAccessCookieHandler.cs: PlatformAccessCookieHandler.AuthenticateAsync"] =
                "reads only: whether the session a platform-access grant was asked for with is live (HasLiveSessionAsync)",
            [Api + "Services/Auth/CallerSessionLiveness.cs: CallerSessionLiveness.IsLiveAsync"] = MintLiveness,
            [Api + "Services/Auth/CallerSessionLiveness.cs: CallerSessionLiveness._sessions"] = MintLiveness,
            [Api + "Services/Auth/CallerSessionLiveness.cs: CallerSessionLiveness.CallerSessionLiveness"] = MintLiveness,
        },
        AllowlistFence.Naming(typeof(IFirstPartyTokenRepository)));

    private const string RefreshService =
        "RefreshTokenService: issues and rotates rows for SessionService, and revokes them";

    private const string MintLiveness =
        "reads only: whether a session still has a live row, for a request before an action mints and for a hub connection (HasLiveSessionAsync)";

    private const string DemoReset = "deletes only: the rows of a demo member it retires (RetireDemoMemberAsync)";

    private const string SessionIssue = "the row of the session IssueSessionAsync issues";
    private const string Rotation =
        "rotation: the successor of an unexpired row of the same session that is live or whose replacement was never used, for an active subject, written in "
        + "the transaction that revokes the rows it replaces; it continues a session and starts none";

    private static readonly EntityWrites RefreshRows = new(typeof(RefreshTokenEntity));

    private static readonly string[] RefreshRowCalls =
    [
        nameof(IRefreshTokenService.CreateRefreshTokenAsync),
        nameof(IRefreshTokenService.RotateRefreshTokenAsync),
        nameof(IFirstPartyTokenRepository.RedeemSessionTokenAsync),
        nameof(IFirstPartyTokenRepository.CreateAsync),
    ];

    /// <summary>
    /// The members that write a <c>refresh_tokens</c> row: the service and repository calls that store
    /// one, the record and entity they are built from, the set they are added to, SQL that inserts
    /// one, and a write that moves a row's expiry or clears its revocation, which extends or revives a
    /// session.
    /// </summary>
    private static readonly AllowlistFence RefreshRowWriters = new(
        "a refresh_tokens row is a session; it is written only by IssueSessionAsync and by rotation, and only "
        + "revoked after",
        new Dictionary<string, string>
        {
            [Api + "Services/Auth/SessionService.cs: SessionService.IssueSessionAsync"] = SessionIssue,
            [Api + "Services/Auth/RefreshTokenService.cs: RefreshTokenService.CreateRefreshTokenAsync"] = SessionIssue,
            [Api + "Services/Auth/SessionService.cs: SessionService.RotateSessionAsync"] = Rotation,
            [Api + "Services/Auth/RefreshTokenService.cs: RefreshTokenService.RotateRefreshTokenAsync"] = Rotation,
            [Repositories + "EfFirstPartyTokenRepository.cs: EfFirstPartyTokenRepository.AddAsync"] =
                "the one place a row is added, for CreateAsync and RedeemSessionTokenAsync",
            [Repositories + "EfFirstPartyTokenRepository.cs: EfFirstPartyTokenRepository.ToRecord"] =
                "reads only: the record of a stored row, for the store's readers",
        },
        RefreshRowWrites);

    private static MemberUses RefreshRowWrites(CSharpCompilation compilation, SourceFile source)
    {
        var model = compilation.GetSemanticModel(source.Tree);
        var writes = !MayNameARefreshRow(source) ? [] : source.Tree.GetRoot().DescendantNodes().Where(node => node switch
        {
            InvocationExpressionSyntax { ArgumentList.Arguments: [{ Expression: LambdaExpressionSyntax { Body: ExpressionSyntax property } }, var value] } call
                when model.BoundLoosely(call) is IMethodSymbol { Name: "SetProperty" } => ExtendsOrRevives(model, property, value.Expression),
            InvocationExpressionSyntax call => RefreshRows.IsAdd(model, call),
            AssignmentExpressionSyntax assignment =>
                ExtendsOrRevives(model, assignment.Left, assignment.Right) || RefreshRows.IsTrackedWrite(model, assignment),
            _ => false,
        });

        return MemberUses.Of(
        [
            compilation.MembersUsing(source, RefreshRowCalls, symbol => RefreshRowCalls.Any(call =>
                symbol.IsMemberOrImplementation(typeof(IRefreshTokenService), call)
                || symbol.IsMemberOrImplementation(typeof(IFirstPartyTokenRepository), call))),
            compilation.MembersConstructing(source, typeof(RefreshTokenRecord), typeof(RefreshTokenEntity)),
            new(
                [.. writes.Select(node => $"{source.Path}: {EnclosingMember.Of(node)}"), .. SqlInserts(source)],
                MayNameARefreshRow(source) ? [.. EntityWrites.Unbound(model, source.Tree.GetRoot()), .. UnboundEdits(model, source)] : []),
        ]);
    }

    /// <summary>The setters and assignments that may move an expiry or clear a revocation, and that the model cannot bind.</summary>
    private static IEnumerable<string> UnboundEdits(SemanticModel model, SourceFile source) =>
        source.Tree.GetRoot().DescendantNodes()
            .Where(node => node switch
            {
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SetProperty" } } call =>
                    model.BoundLoosely(call) is null,
                AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: nameof(RefreshTokenEntity.ExpiresAt) or nameof(RefreshTokenEntity.RevokedAt) } target } =>
                    model.BoundLoosely(target) is null,
                _ => false,
            })
            .Select(node => $"{source.Path}: {EnclosingMember.Of(node)}");

    /// <summary>
    /// The files read: those that name the rows' set, the entity or the record. One that takes a row from another
    /// type's method into a <c>var</c> and names none of them is not seen.
    /// </summary>
    private static bool MayNameARefreshRow(SourceFile source) => source.MayName(["RefreshToken"]);

    /// <summary>
    /// A write that moves an expiry, or sets a revocation to nothing. A revoke sets <c>RevokedAt</c>
    /// to a time, which this does not count.
    /// </summary>
    private static bool ExtendsOrRevives(SemanticModel model, ExpressionSyntax target, ExpressionSyntax value) =>
        model.BoundLoosely(target) is IPropertySymbol property
        && (RefreshRows.Is(property.ContainingType) || property.ContainingType.Is(typeof(RefreshTokenRecord)))
        && property.Name switch
        {
            nameof(RefreshTokenEntity.ExpiresAt) => true,
            nameof(RefreshTokenEntity.RevokedAt) => IsNothing(value),
            _ => false,
        };

    private static bool IsNothing(ExpressionSyntax value) => value switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsNothing(parenthesized.Expression),
        CastExpressionSyntax cast => IsNothing(cast.Expression),
        LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.NullLiteralExpression)
            || literal.IsKind(SyntaxKind.DefaultLiteralExpression),
        DefaultExpressionSyntax => true,
        _ => false,
    };

    private const string SessionShape =
        "session shape (IJwtService.GenerateAccessToken without scopes)";

    private const string GrantShape =
        "grant shape (with scopes), a credential of another kind than a session";

    /// <summary>
    /// The members that mint an access token. The three of the session shape issue or renew a
    /// <c>refresh_tokens</c> row; the rest carry scopes, so the session handlers do not take them.
    /// </summary>
    private static readonly AllowlistFence AccessTokenMinters = new(
        "an access token is minted only with a session row or from a grant",
        new Dictionary<string, string>
        {
            [Api + "Services/Auth/SessionService.cs: SessionService.IssueSessionAsync"] =
                SessionShape + ", beside the row it issues",
            [Api + "Services/Auth/SessionService.cs: SessionService.RotateSessionAsync"] =
                SessionShape + ", from a live row it rotates",
            [Api + "Services/Auth/OidcAuthService.cs: OidcAuthService.RefreshSessionAsync"] =
                SessionShape + ", from a live row it keeps when rotation is off, for an active subject",
            [Api + "Services/Identity/AuthorizationService.cs: AuthorizationService.GenerateJwtFromDirectGrantAsync"] =
                GrantShape + ": a live direct grant's token exchanged for a JWT with its scopes and grant id",
            [Api + "Services/Auth/OAuthTokenService.cs: OAuthTokenService.GenerateAccessTokenAsync"] =
                GrantShape + ": an OAuth grant's access token, with its grant id",
            [Api + "Controllers/V4/PlatformAdmin/PlatformAccessController.cs: PlatformAccessController.Access"] =
                GrantShape + ": a platform admin's tenant-pinned platform-access token, for a caller already "
                + "signed in as one",
            [Api + "Controllers/V4/Connectors/CareLinkConnectController.cs: CareLinkConnectController.DesktopToken"] =
                GrantShape + ": a ten-minute connector-scoped token for the signed-in caller's desktop CareLink connect",
        },
        AllowlistFence.Using(typeof(IJwtService), nameof(IJwtService.GenerateAccessToken)));

    private static readonly IReadOnlyDictionary<string, AllowlistFence> Fences =
        new Dictionary<string, AllowlistFence>
        {
            [nameof(Issuers)] = Issuers,
            [nameof(LoginCodes)] = LoginCodes,
            [nameof(TokenStoreHolders)] = TokenStoreHolders,
            [nameof(RefreshRowWriters)] = RefreshRowWriters,
            [nameof(AccessTokenMinters)] = AccessTokenMinters,
        };

    public static TheoryData<string> FenceNames => new(Fences.Keys);

    [Theory]
    [MemberData(nameof(FenceNames))]
    public void OnlyTheAllowlistDoesIt(string fence) => Fences[fence].ShouldAdmitOnlyTheListed(
        "send a person's sign-in through SignInCompletion, and allowlist any other member with its reason: the proof it "
        + "holds, or why it is not a person's sign-in");

    [Theory]
    [MemberData(nameof(FenceNames))]
    public void EveryAllowlistEntryStillDoesIt(string fence) => Fences[fence].ShouldHaveNoStaleEntry();

    private const string Usings = """
        global using Nocturne.Core.Contracts.Auth;
        global using Nocturne.Infrastructure.Data;
        global using Nocturne.Infrastructure.Data.Entities;
        global using Microsoft.EntityFrameworkCore;
        """;

    private const string Record = "new RefreshTokenRecord(default, null!, default, null, null, null, null, default, default, null, null, null, null)";

    [Theory]
    [InlineData(nameof(Issuers), "class Elsewhere { Task M(ISessionService s) => s.IssueSessionAsync(default, null!); }")]
    [InlineData(nameof(LoginCodes), "class Elsewhere { object M() => LoginCodePurpose.Login; }")]
    [InlineData(nameof(TokenStoreHolders), "class Elsewhere { object M(IServiceProvider p) => p.GetRequiredService<IFirstPartyTokenRepository>(); }")]
    [InlineData(nameof(RefreshRowWriters), "class Elsewhere { Task M(IFirstPartyTokenRepository r, RefreshTokenRecord old) => r.CreateAsync(old with { Id = default }); }")]
    [InlineData(nameof(AccessTokenMinters), "class Elsewhere { string M(IJwtService j) => j.GenerateAccessToken(null!, [], []); }")]
    public void AnUnlistedMemberIsReported(string fence, string source)
    {
        var elsewhere = new SourceFile(Api + "Controllers/V4/Elsewhere.cs", source);

        Fences[fence].Unlisted(elsewhere, Usings).Should().Equal(Api + "Controllers/V4/Elsewhere.cs: Elsewhere.M");
    }

    [Theory]
    [InlineData(
        nameof(Issuers), "Controllers/Authentication/LoginHandoffController.cs", "LoginHandoffController.ExchangeLoginCode",
        "class LoginHandoffController { Task ExchangeLoginCode() => Task.CompletedTask; }",
        "class LoginHandoffController { Task ExchangeLoginCode(ISessionService s) => s.IssueSessionAsync(default, null!); }")]
    [InlineData(
        nameof(LoginCodes), "Controllers/V4/PlatformAdmin/TenantController.cs", "TenantController.IssueLoginCode",
        "class TenantController { object IssueLoginCode() => LoginCodePurpose.OperatorRecovery; }",
        "class TenantController { object IssueLoginCode() => LoginCodePurpose.Login; }")]
    [InlineData(
        nameof(TokenStoreHolders), "Hubs/HubCredentialVerifier.cs", "HubCredentialVerifier.HasSessionAsync",
        "class HubCredentialVerifier { Task<bool> HasSessionAsync() => Task.FromResult(true); }",
        "class HubCredentialVerifier { object HasSessionAsync(IServiceProvider s) => s.GetRequiredService<IFirstPartyTokenRepository>(); }")]
    [InlineData(
        nameof(RefreshRowWriters), "Services/Auth/RefreshTokenService.cs", "RefreshTokenService.CreateRefreshTokenAsync",
        "class RefreshTokenService { Task CreateRefreshTokenAsync(IFirstPartyTokenRepository r) => r.HasLiveSessionAsync(default, null!, default); }",
        "class RefreshTokenService { Task CreateRefreshTokenAsync(IFirstPartyTokenRepository s, RefreshTokenRecord r) => s.CreateAsync(r); }")]
    public void AnEntryWhoseMemberNoLongerDoesItIsStale(string fence, string file, string member, string without, string with)
    {
        var entry = $"{Api}{file}: {member}";

        Fences[fence].Stale(new SourceFile(Api + file, without), Usings).Should().Contain(entry);
        Fences[fence].Stale(new SourceFile(Api + file, with), Usings).Should().NotContain(entry);
    }

    [Theory]
    [InlineData("class C { Task M(ISessionService s) => s.IssueSessionAsync(default, null!); }", "C.M")]
    [InlineData("class C { Task M(Nocturne.API.Services.Auth.SessionService s) => s.IssueSessionAsync(default, null!); }", "C.M")]
    [InlineData("class C { Task? M(ISessionService? s) => s?.IssueSessionAsync(default, null!); }", "C.M")]
    [InlineData("class C { void Use(Delegate d) { } void M(ISessionService s) => Use(s.IssueSessionAsync); }", "C.M")]
    [InlineData("class C { static ISessionService s = null!; Func<Task> F = () => s.IssueSessionAsync(default, null!); }", "C.F")]
    [InlineData("class O { class C { C(ISessionService s) => s.IssueSessionAsync(default, null!); } }", "O.C.C")]
    [InlineData("using S = Nocturne.Core.Contracts.Auth.ISessionService;\nclass C { Task M(S s) => s.IssueSessionAsync(default, null!); }", "C.M")]
    [InlineData("class C { object M(ISessionService s) => s.RotateSessionAsync(null!, null!); }", null)]
    [InlineData("class Other { public void IssueSessionAsync() { } } class C { void M(Other o) => o.IssueSessionAsync(); }", null)]
    public void FindsTheIssuingMember(string source, string? expected) => Finds(Issuers, source, expected);

    [Theory]
    [InlineData("class C { object M(IRefreshTokenService r) => r.CreateRefreshTokenAsync(default); }", "C.M")]
    [InlineData("class C { object M(IFirstPartyTokenRepository r) => r.RedeemSessionTokenAsync(default, null!); }", "C.M")]
    [InlineData("class C { object M() => " + Record + "; }", "C.M")]
    [InlineData("class C { object M() => new Nocturne.Infrastructure.Data.Entities.RefreshTokenEntity { Id = default }; }", "C.M")]
    [InlineData("class C { RefreshTokenEntity M() => new(); }", "C.M")]
    [InlineData("using Row = Nocturne.Infrastructure.Data.Entities.RefreshTokenEntity;\nclass C { object M() => new Row(); }", "C.M")]
    [InlineData("class C { void M(NocturneDbContext db, RefreshTokenEntity e) => db.RefreshTokens.Add(e); }", "C.M")]
    [InlineData("class C { void M(NocturneDbContext db, RefreshTokenEntity e) => db.Add(e); }", "C.M")]
    [InlineData("class C { void M(NocturneDbContext db, RefreshTokenEntity e) => db.Entry(e).State = EntityState.Added; }", "C.M")]
    [InlineData("class C { void M(SubjectEntity s, RefreshTokenEntity e) => s.RefreshTokens.Add(e); }", "C.M")]
    [InlineData("class C { const string Sql = \"INSERT INTO refresh_tokens (id) VALUES (@id)\"; }", "C.Sql")]
    [InlineData("class C { string M(int id) => $\"insert into public.\\\"refresh_tokens\\\" (id) values ({id})\"; }", "C.M")]
    [InlineData("class C { bool M(NocturneDbContext db) => db.RefreshTokens.Any(t => t.SubjectId == default); }", null)]
    [InlineData("class C { void M(NocturneDbContext db) => db.OAuthRefreshTokens.Add(new OAuthRefreshTokenEntity()); }", null)]
    [InlineData("class C { const string Sql = \"INSERT INTO oauth_refresh_tokens (id) VALUES (@id)\"; }", null)]
    [InlineData("class C { IFirstPartyTokenRepository _r = null!; Task M(RefreshTokenRecord r) => _r.CreateAsync(r); }", "C.M")]
    [InlineData("class C { IFirstPartyTokenRepository? R { get; } Task M(RefreshTokenRecord r) => this.R!.CreateAsync(r); }", "C.M")]
    [InlineData("class C { IFirstPartyTokenRepository? _r = null; Task? M(RefreshTokenRecord r) => _r?.CreateAsync(r); }", "C.M")]
    [InlineData("class C { Task M(IServiceProvider p, RefreshTokenRecord r) { var s = p.GetRequiredService<IFirstPartyTokenRepository>(); return s.CreateAsync(r); } }", "C.M")]
    [InlineData("class C { Task M(IServiceProvider p, RefreshTokenRecord r) => p.GetRequiredService<IFirstPartyTokenRepository>().CreateAsync(r); }", "C.M")]
    [InlineData("class Other { public Task CreateAsync(object x) => Task.CompletedTask; } class C { IFirstPartyTokenRepository _r = null!; Task M(Other t) => t.CreateAsync(1); }", null)]
    [InlineData("class C { object M(NocturneDbContext db, RefreshTokenEntity e) => db.Set<RefreshTokenEntity>().AddAsync(e); }", "C.M")]
    [InlineData("class C { object M(NocturneDbContext db, OAuthRefreshTokenEntity e) => db.Set<OAuthRefreshTokenEntity>().AddAsync(e); }", null)]
    [InlineData("class C { Task M(NocturneDbContext db) => db.RefreshTokens.Where(t => t.Id == default).ExecuteUpdateAsync(u => u.SetProperty(t => t.ExpiresAt, DateTime.UtcNow)); }", "C.M")]
    [InlineData("class C { Task M(NocturneDbContext db) => db.RefreshTokens.ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)null)); }", "C.M")]
    [InlineData("class C { Task M(NocturneDbContext db) => db.RefreshTokens.ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, DateTime.UtcNow)); }", null)]
    [InlineData("class C { void M(RefreshTokenEntity e) => e.RevokedAt = null; }", "C.M")]
    [InlineData("class C { void M(RefreshTokenEntity e) => e.RevokedAt = DateTime.UtcNow; }", null)]
    [InlineData("class C { void M(RefreshTokenEntity e) => e.ExpiresAt = default; }", "C.M")]
    [InlineData("class C { object M(RefreshTokenRecord r) => r with { ExpiresAt = default }; }", "C.M")]
    [InlineData("class C { object M(RefreshTokenRecord r) => r with { RevokedAt = default }; }", "C.M")]
    [InlineData("class C { void M(RefreshTokenEntity e, LoginCodeEntity c) => c.ExpiresAt = default; }", null)]
    [InlineData("class C { void M(NocturneDbContext db) => db.Refresh\\u0054okens.Add(null!); }", "C.M")]
    [InlineData("class C { const string Sql = \"INSERT INTO refresh\\u005ftokens (id) VALUES (@id)\"; }", "C.Sql")]
    public void FindsTheMemberWritingARefreshRow(string source, string? expected) => Finds(RefreshRowWriters, source, expected);

    [Theory]
    [InlineData("class C { string M(IJwtService j) => j.GenerateAccessToken(null!, [], []); }", "C.M")]
    [InlineData("class C { string M(IJwtService j) => j.GenerateAccessToken(null!, [], [], scopes: [\"x\"]); }", "C.M")]
    [InlineData("class C { string M(Nocturne.API.Services.Auth.JwtService j) => j.GenerateAccessToken(null!, [], []); }", "C.M")]
    [InlineData("class C { object M(IJwtService j) => j.ValidateAccessToken(\"t\"); }", null)]
    [InlineData("class Other { public void GenerateAccessToken() { } } class C { void M(Other o) => o.GenerateAccessToken(); }", null)]
    public void FindsTheMemberMintingAnAccessToken(string source, string? expected) => Finds(AccessTokenMinters, source, expected);

    [Theory]
    [InlineData("class C { object M() => LoginCodePurpose.Login; }", "C.M")]
    [InlineData("class C { LoginCodePurpose[] P = [Nocturne.Infrastructure.Data.Entities.LoginCodePurpose.Login]; }", "C.P")]
    [InlineData("class C { bool M(LoginCodeEntity c) => c.Purpose == LoginCodePurpose.Login; }", "C.M")]
    [InlineData("using static Nocturne.Infrastructure.Data.Entities.LoginCodePurpose;\nclass C { bool M(LoginCodeEntity c) => c.Purpose is Login; }", "C.M")]
    [InlineData("using P = Nocturne.Infrastructure.Data.Entities.LoginCodePurpose;\nclass C { object M() => P.Login; }", "C.M")]
    [InlineData("class C { object M() => LoginCodePurpose.OperatorRecovery; }", null)]
    [InlineData("class C { object M() => AuthAuditEventType.Login; }", null)]
    public void FindsTheMemberNamingALoginCode(string source, string? expected) => Finds(LoginCodes, source, expected);

    [Theory]
    [InlineData("class C { private readonly IFirstPartyTokenRepository _r = null!; }", "C._r")]
    [InlineData("class C { C(IFirstPartyTokenRepository r) { } }", "C.C")]
    [InlineData("class C { object M(IServiceProvider p) => p.GetRequiredService<IFirstPartyTokenRepository>(); }", "C.M")]
    [InlineData("using Store = Nocturne.Core.Contracts.Auth.IFirstPartyTokenRepository;\nclass C { C(Store r) { } }", "C.C")]
    [InlineData("class C : IFirstPartyTokenRepository { }", null)]
    [InlineData("class C { C(IOAuthTokenRepository r) { } }", null)]
    public void FindsTheMemberHoldingTheStore(string source, string? expected) => Finds(TokenStoreHolders, source, expected);

    [Theory]
    [InlineData("class C { void M(NocturneDbContext db) => db.RefreshTokens.AddRange(Missing.Rows()); }")]
    [InlineData("class C { object M(NocturneDbContext db) => db.RefreshTokens.ExecuteUpdateAsync(u => u.SetProperty(t => t.ExpiresAt, Missing.Later())); }")]
    [InlineData("class C { void M(Missing row, RefreshTokenEntity e) => row.RevokedAt = null; }")]
    public void ARowWriteTheScanCannotBindIsReported(string source)
    {
        var found = RefreshRowWriters.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Concat(found.Members).Should().NotBeEmpty();
    }

    [Fact]
    public void ANameTheScanCannotBindIsReported() =>
        Issuers.FoundIn(new SourceFile("src/X.cs", "class C { object M(Missing m) => m.IssueSessionAsync(); }")).Unbound.Should().ContainSingle();

    private static void Finds(AllowlistFence fence, string source, string? expected)
    {
        var found = fence.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected is null ? [] : [$"src/X.cs: {expected}"]);
    }

    private static IEnumerable<string> SqlInserts(SourceFile source) =>
        SqlLiterals.In(source.Tree)
            .Where(literal => InsertIntoRefreshTokens().IsMatch(literal.Text))
            .Select(literal => $"{source.Path}: {EnclosingMember.Of(literal.Node)}")
            .Distinct();

    [GeneratedRegex("""insert\s+into\s+(?:"?public"?\.)?"?refresh_tokens\b""", RegexOptions.IgnoreCase)]
    private static partial Regex InsertIntoRefreshTokens();
}
