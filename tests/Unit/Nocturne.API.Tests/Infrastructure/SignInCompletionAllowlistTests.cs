using Microsoft.AspNetCore.Http;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// What finishes a sign-in is written once, in <c>SignInCompletion</c>: last-login, the
/// <see cref="AuthAuditEventType.Login"/> row and the step-up token; and the session cookies are
/// written from its outcome by <c>ApplySignInAsync</c>. The members below are the only others allowed
/// to do one of those, each with its reason. The module trusts three things its caller says: that the
/// attempt's subject is the one its method proved (<see cref="SignInAttempt"/>), that no membership is
/// to be checked (<c>SignInAdmission.Invite</c>, <c>SignInAdmission.Account</c>, and the
/// <c>EnrolmentStanding.WithoutTenant</c> an enrolment turns into the second) and that the code was
/// verified (<c>SecondFactorProof.CodeVerified</c>). So the members that build an attempt or hold the
/// module, and those that construct the others and the verified code result, are pinned too. A new
/// member is added deliberately or not at all.
/// </summary>
/// <remarks>
/// <see cref="SessionIssueAllowlistTests"/> pins who issues the session. Each use is bound, so an alias, a
/// <c>using static</c>, a target-typed <c>new(...)</c> and a <c>with</c> copy count. Not seen: a <c>Login</c> row
/// whose event type is written as the literal string; a session cookie appended under a name read into a
/// local first, under an unbound name of another spelling, or written as a raw <c>Set-Cookie</c> header (the
/// cookie still needs a token a fenced minter made). An allowlist key names a member, not an overload, so a new
/// overload of a listed member shares its entry.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class SignInCompletionAllowlistTests
{
    private const string Api = "src/API/Nocturne.API/";
    private const string Module = Api + "Services/Auth/SignInCompletion.cs: SignInCompletion.CompleteAsync";
    private const string ModuleReason = "the sign-in completion";
    private const string Enrolment = Api + "Services/Auth/PasskeyEnrolment.cs: PasskeyEnrolment.";

    private const string LastLogin = nameof(SubjectEntity.LastLoginAt);

    /// <summary>
    /// The members that move last-login: a call of <c>UpdateLastLoginAsync</c>, an edit given one, by name or
    /// by position, and a write to the row's property.
    /// </summary>
    private static readonly AllowlistFence LastLoginWriters = new(
        "last-login moves only when a sign-in completes",
        new Dictionary<string, string>
        {
            [Module] = ModuleReason,
            [Api + "Services/Auth/SubjectService.cs: SubjectService.UpdateLastLoginAsync"] =
                "the edit the sign-in completion asks for",
            ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SubjectRepository.cs: SubjectRepository.ApplyEditAsync"] =
                "applies a SubjectEdit, which names last-login only in UpdateLastLoginAsync",
            [Api + "Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.ImportScopedSnapshot"] =
                "dev-only (SessionIssueAllowlistTests): restores a snapshot's subjects as exported",
            [Api + "Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.ImportSnapshot"] =
                "dev-only (SessionIssueAllowlistTests): restores a whole instance's subjects as exported",
        },
        (compilation, source) => MemberUses.Of(
        [
            compilation.MembersUsing(
                source,
                [nameof(ISubjectService.UpdateLastLoginAsync)],
                symbol => symbol.IsMemberOrImplementation(typeof(ISubjectService), nameof(ISubjectService.UpdateLastLoginAsync))),
            compilation.MembersWriting(source, [LastLogin], symbol => symbol.IsMember(typeof(SubjectEntity), LastLogin) || symbol.IsMember(typeof(SubjectEdit), LastLogin)),
            EditsGivenALastLogin(compilation, source),
        ]));

    private static MemberUses EditsGivenALastLogin(CSharpCompilation compilation, SourceFile source)
    {
        var model = compilation.GetSemanticModel(source.Tree);
        return new(
            [.. compilation.Creations(source.Tree)
                .Where(creation => creation.Type.Is(typeof(SubjectEdit)))
                .Where(creation => model.GetOperation(creation.Node) is not IObjectCreationOperation operation
                    || operation.Arguments.Any(argument => argument is { ArgumentKind: ArgumentKind.Explicit, Parameter.Name: LastLogin }))
                .Where(creation => creation.Node is not WithExpressionSyntax)
                .Select(creation => $"{source.Path}: {EnclosingMember.Of(creation.Node)}")],
            []);
    }

    private static readonly AllowlistFence LoginRowWriters = new(
        "the Login row is written by the sign-in completion",
        new Dictionary<string, string>
        {
            [Module] = ModuleReason + ": the success row, and the pending row when a code is owed",
            [Api + "Controllers/Authentication/PasskeyController.cs: PasskeyController.RecoveryVerify"] =
                "the pending row (success false) of a spent recovery code, which issues no session but a recovery "
                + "session admitting one enrolment; the sign-in with what is enrolled writes the success row",
        },
        AllowlistFence.Using(typeof(AuthAuditEventType), nameof(AuthAuditEventType.Login)));

    private static readonly AllowlistFence StepUpMinters = new(
        "a step-up token is minted only when the gate owes a code",
        new Dictionary<string, string> { [Module] = ModuleReason },
        AllowlistFence.Using(typeof(ITotpService), nameof(ITotpService.CreateStepUpTokenAsync)));

    private const string RefreshesTheSession = "refresh: the renewed pair of a session the caller already holds";
    private const string IssuesItself = "sets the cookies of the session it issues (SessionIssueAllowlistTests)";

    private static readonly AllowlistFence SessionCookieWriters = new(
        "the session cookies of a sign-in are written by ApplySignInAsync",
        new Dictionary<string, string>
        {
            [Api + "Extensions/SignInOutcomeExtensions.cs: SignInOutcomeExtensions.ApplySignInAsync"] =
                "every sign-in the module completes",
            [Api + "Extensions/SessionCookieExtensions.cs: SessionCookieExtensions.SetSessionCookies"] =
                "the token-pair overload, handing to the one writer",
            [Api + "Controllers/Authentication/LoginHandoffController.cs: LoginHandoffController.ExchangeLoginCode"] =
                IssuesItself,
            [Api + "Controllers/V4/Demo/DemoSessionController.cs: DemoSessionController.CreateSession"] = IssuesItself,
            [Api + "Controllers/V4/DevOnly/DevAuthController.cs: DevAuthController.IssueSessionAsync"] = IssuesItself,
            [Api + "Controllers/Authentication/OidcController.cs: OidcController.Refresh"] = RefreshesTheSession,
            [Api + "Controllers/Authentication/OidcController.cs: OidcController.SetSessionCookies"] =
                RefreshesTheSession + "; the helper Refresh calls",
            [Api + "Middleware/Handlers/SessionCookieHandler.cs: SessionCookieHandler.TryRefreshSessionAsync"] =
                RefreshesTheSession + ", silently, when its access token has expired",
            [Api + "Middleware/Handlers/SessionCookieHandler.cs: SessionCookieHandler.SetSessionCookies"] =
                RefreshesTheSession + "; the helper TryRefreshSessionAsync calls",
        },
        AllowlistFence.Using(
            [SetCookies],
            symbol => symbol.IsMember(typeof(SessionCookieExtensions), SetCookies)
                || symbol.IsMember(typeof(OidcController), SetCookies)
                || symbol.IsMember(typeof(SessionCookieHandler), SetCookies)));

    private const string SetCookies = nameof(SessionCookieExtensions.SetSessionCookies);

    private static readonly string[] SessionCookieNames =
    [
        nameof(CookieSettings.AccessTokenName), nameof(CookieSettings.RefreshTokenName),
        nameof(SessionCookieExtensions.IsAuthenticatedCookieName),
    ];

    private static readonly AllowlistFence SessionCookieAppenders = new(
        "the session cookies are appended by SetSessionCookies alone, so their attributes cannot drift",
        new Dictionary<string, string>
        {
            [Api + "Extensions/SessionCookieExtensions.cs: SessionCookieExtensions.SetSessionCookies"] =
                "the one writer",
        },
        SessionCookieAppends);

    private static MemberUses SessionCookieAppends(CSharpCompilation compilation, SourceFile source)
    {
        if (!source.MayName(SessionCookieNames))
            return MemberUses.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var uses = new MemberUses([], []);
        foreach (var call in source.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var names = call.ArgumentList.DescendantNodes().OfType<SimpleNameSyntax>()
                .Select(name => (Name: name.Identifier.ValueText, Symbol: model.BoundLoosely(name)))
                .Where(name => name.Symbol is null ? SessionCookieNames.Contains(name.Name) : IsSessionCookieName(name.Symbol))
                .ToList();
            if (names.Count == 0)
                continue;

            var isAppend = IsCookieAppend(model, call);
            if (isAppend is false)
                continue;

            var isBound = isAppend is true && names.Any(name => name.Symbol is not null);
            (isBound ? uses.Members : uses.Unbound).Add($"{source.Path}: {EnclosingMember.Of(call)}");
        }

        return uses.Distinct();
    }

    /// <summary>Whether <paramref name="call"/> appends a response cookie, or null when the model cannot bind it.</summary>
    private static bool? IsCookieAppend(SemanticModel model, InvocationExpressionSyntax call) => model.GetSymbolInfo(call) switch
    {
        { Symbol: { } called } => called.IsMemberOrImplementation(typeof(IResponseCookies), nameof(IResponseCookies.Append)),
        { CandidateSymbols: { IsEmpty: false } overloads } =>
            overloads.Any(called => called.IsMemberOrImplementation(typeof(IResponseCookies), nameof(IResponseCookies.Append))),
        _ => null,
    };

    private static bool IsSessionCookieName(ISymbol? symbol) =>
        symbol.IsMember(typeof(CookieSettings), nameof(CookieSettings.AccessTokenName))
        || symbol.IsMember(typeof(CookieSettings), nameof(CookieSettings.RefreshTokenName))
        || symbol.IsMember(typeof(SessionCookieExtensions), nameof(SessionCookieExtensions.IsAuthenticatedCookieName));

    private static readonly AllowlistFence TrustedClaimBuilders = new(
        "the module checks no membership for Invite or Account and asks no gate for CodeVerified",
        new Dictionary<string, string>
        {
            [Api + "Controllers/Authentication/TotpController.cs: TotpController.Login"] =
                "maps a step-up token VerifyStepUpAsync accepted with the code: the token carries the admission its "
                + "primary factor decided (an invite, a tenant or none) and is redeemed only on its minting host",
            [Api + "Services/Auth/OidcAuthService.cs: OidcAuthService.CompleteLoginAsync"] =
                "the callback's own admission, before the subject is made: a valid join-link invite to the resolved "
                + "tenant, or on a host with no tenant an existing subject or a link that authorises an account",
            [Api + "Controllers/Authentication/PasskeyController.cs: PasskeyController.TenantInviteComplete"] =
                "a creation link whose tenant was refused: the passkey is stored and the account is a member nowhere",
            [Enrolment + "CompleteAsync"] =
                "the account a join answered EnrolmentStanding.WithoutTenant for, which only the creation link listed "
                + "above builds",
            [Api + "Services/Auth/TotpService.cs: TotpService.VerifyStepUpAsync"] =
                "the result of a code accepted for the subject its step-up token names",
        },
        (compilation, source) => compilation.MembersConstructing(
            source,
            typeof(SignInAdmission.Invite), typeof(SignInAdmission.Account), typeof(EnrolmentStanding.WithoutTenant),
            typeof(SecondFactorProof.CodeVerified), typeof(TotpLoginResult)));

    private const string Passkey = Api + "Controllers/Authentication/PasskeyController.cs: PasskeyController.";
    private const string Totp = Api + "Controllers/Authentication/TotpController.cs: TotpController.";
    private const string Setup = Api + "Controllers/V4/SetupController.cs: SetupController.";
    private const string Oidc = Api + "Services/Auth/OidcAuthService.cs: OidcAuthService.";
    private const string HoldsTheModule = "holds the module for the attempts the members listed beside it build";

    /// <summary>
    /// The members that build a <see cref="SignInAttempt"/>, call a helper that builds one for them,
    /// or hold the module. The module signs in whichever subject the attempt names.
    /// </summary>
    private static readonly AllowlistFence SignInAttempts = new(
        "the module signs in the subject an attempt names; an attempt is built only after its method proved "
        + "that subject",
        new Dictionary<string, string>
        {
            [Passkey + "LoginComplete"] =
                "the subject of a passkey assertion CompleteAssertionAsync verified against its challenge",
            [Enrolment + "SignInAsync"] =
                "the subject CompleteRegistrationAsync just stored a passkey for, against the challenge minted for that "
                + "subject and flow, once the flow's join answered that the person is a member or stands without a tenant",
            [Totp + "Login"] = "the subject the step-up token names, once VerifyStepUpAsync accepted its code",
            [Oidc + "CompleteLoginAsync"] =
                "the subject linked to the identity in the claims it is handed (HandleCallbackAsync)",
            [Oidc + "HandleCallbackAsync"] =
                "calls CompleteLoginAsync with the claims ValidateCallbackAndParseIdTokenAsync accepted: the state "
                + "cookie, the nonce and the provider's code exchange",
            [Module] =
                "the attempt it was handed, for the same subject, with its trusted device dropped when that is gone",
            [Setup + "SignInOwnerAsync"] = "the setup owner its caller proved (OidcCallback)",
            [Setup + "OidcCallback"] =
                "calls SignInOwnerAsync for the subject HandleSetupCallbackAsync linked, on the sole tenant while it "
                + "has no owner",
            [Enrolment + "_signIn"] = HoldsTheModule,
            [Enrolment + "PasskeyEnrolment"] = HoldsTheModule,
            [Passkey + "_signIn"] = HoldsTheModule,
            [Passkey + "PasskeyController"] = HoldsTheModule,
            [Totp + "_signIn"] = HoldsTheModule,
            [Totp + "TotpController"] = HoldsTheModule,
            [Setup + "_signIn"] = HoldsTheModule,
            [Setup + "SetupController"] = HoldsTheModule,
            [Oidc + "_signIn"] = HoldsTheModule,
            [Oidc + "OidcAuthService"] = HoldsTheModule,
            [Api + "Extensions/ServiceRegistrationExtensions.cs: ServiceRegistrationExtensions.AddAuthenticationAndIdentity"] =
                "registers the module",
        },
        (compilation, source) => MemberUses.Of(
        [
            compilation.MembersConstructing(source, typeof(SignInAttempt)),
            compilation.MembersNaming(source, [typeof(SignInCompletion)]),
            compilation.MembersUsing(
                source,
                [SignInOwner, CompleteLogin],
                symbol => symbol.IsMember(typeof(SetupController), SignInOwner) || symbol.IsMember(typeof(OidcAuthService), CompleteLogin)),
        ]));

    private const string SignInOwner = "SignInOwnerAsync";

    private const string CompleteLogin = "CompleteLoginAsync";

    private static readonly IReadOnlyDictionary<string, AllowlistFence> Fences =
        new Dictionary<string, AllowlistFence>
        {
            [nameof(LastLoginWriters)] = LastLoginWriters,
            [nameof(LoginRowWriters)] = LoginRowWriters,
            [nameof(StepUpMinters)] = StepUpMinters,
            [nameof(SessionCookieWriters)] = SessionCookieWriters,
            [nameof(SessionCookieAppenders)] = SessionCookieAppenders,
            [nameof(TrustedClaimBuilders)] = TrustedClaimBuilders,
            [nameof(SignInAttempts)] = SignInAttempts,
        };

    public static TheoryData<string> FenceNames => new(Fences.Keys);

    private const string Admissions = "send a person's sign-in through SignInCompletion, and allowlist any other member with its reason: "
        + "the proof it holds, or why it is not a person's sign-in";

    [Theory]
    [MemberData(nameof(FenceNames))]
    public void OnlyTheAllowlistDoesIt(string fence) => Fences[fence].ShouldAdmitOnlyTheListed(Admissions);

    [Theory]
    [MemberData(nameof(FenceNames))]
    public void EveryAllowlistEntryStillDoesIt(string fence) => Fences[fence].ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData(
        nameof(LoginRowWriters), "Controllers/Authentication/PasskeyController.cs", "PasskeyController.RecoveryVerify",
        "class PasskeyController { object RecoveryVerify() => AuthAuditEventType.FailedAuth; }",
        "class PasskeyController { object RecoveryVerify() => AuthAuditEventType.Login; }")]
    [InlineData(
        nameof(SignInAttempts), "Controllers/Authentication/TotpController.cs", "TotpController.Login",
        "class TotpController { Task Login() => Task.CompletedTask; }",
        "class TotpController { SignInAttempt Login() => new(default, default, null!, null!, null!); }")]
    [InlineData(
        nameof(LastLoginWriters), "Services/Auth/SubjectService.cs", "SubjectService.UpdateLastLoginAsync",
        "class SubjectService { object UpdateLastLoginAsync() => new SubjectEdit(Name: \"n\"); }",
        "class SubjectService { object UpdateLastLoginAsync() => new SubjectEdit(LastLoginAt: default); }")]
    public void AnEntryWhoseMemberNoLongerDoesItIsStale(string fence, string file, string member, string without, string with)
    {
        var entry = $"{Api}{file}: {member}";

        Fences[fence].Stale(new SourceFile(Api + file, without), Usings).Should().Contain(entry);
        Fences[fence].Stale(new SourceFile(Api + file, with), Usings).Should().NotContain(entry);
    }

    private const string Usings = """
        global using Nocturne.API.Extensions;
        global using Nocturne.API.Services.Auth;
        global using Nocturne.Core.Contracts.Auth;
        global using Nocturne.Core.Models.Authorization;
        global using Nocturne.Core.Models.Configuration;
        global using Nocturne.Infrastructure.Data.Entities;
        """;

    [Theory]
    [InlineData(nameof(LastLoginWriters), "class C { Task M(ISubjectService s) => s.UpdateLastLoginAsync(default); }", "C.M")]
    [InlineData(nameof(LastLoginWriters), "class C { Task M(SubjectService s) => s.UpdateLastLoginAsync(default); }", "C.M")]
    [InlineData(nameof(LastLoginWriters), "class C { Task M(ISubjectService s) => s.GetSubjectByIdAsync(default); }", null)]
    [InlineData(nameof(LastLoginWriters), "class C { object M() => new SubjectEdit(LastLoginAt: default); }", "C.M")]
    [InlineData(nameof(LastLoginWriters), "class C { SubjectEdit M() => new(LastLoginAt: default); }", "C.M")]
    [InlineData(nameof(LastLoginWriters), "class C { object M(SubjectEdit e) => e with { LastLoginAt = default }; }", "C.M")]
    [InlineData(nameof(LastLoginWriters), "class C { object M(SubjectEdit e) => e with { Name = \"n\" }; }", null)]
    [InlineData(nameof(LastLoginWriters), "class C { object M() => new SubjectEdit(Name: \"n\"); }", null)]
    [InlineData(nameof(LastLoginWriters), "class C { void M(SubjectEntity s) => s.LastLoginAt = default; }", "C.M")]
    [InlineData(nameof(LastLoginWriters), "class C { object M() => new SubjectEntity { LastLoginAt = default }; }", "C.M")]
    [InlineData(nameof(LastLoginWriters), "class C { DateTime? M(SubjectEntity s) => s.LastLoginAt; }", null)]
    [InlineData(nameof(LastLoginWriters), "class Dto { public DateTime? LastLoginAt; } class C { void M(Dto d) => d.LastLoginAt = null; }", null)]
    [InlineData(nameof(LoginRowWriters), "class C { object M() => AuthAuditEventType.Login; }", "C.M")]
    [InlineData(nameof(LoginRowWriters), "class C { string T = Nocturne.Core.Contracts.Auth.AuthAuditEventType.Login; }", "C.T")]
    [InlineData(nameof(LoginRowWriters), "using static Nocturne.Core.Contracts.Auth.AuthAuditEventType;\nclass C { string M() => Login; }", "C.M")]
    [InlineData(nameof(LoginRowWriters), "using E = Nocturne.Core.Contracts.Auth.AuthAuditEventType;\nclass C { string M() => E.Login; }", "C.M")]
    [InlineData(nameof(LoginRowWriters), "class C { object M() => AuthAuditEventType.Logout; }", null)]
    [InlineData(nameof(LoginRowWriters), "class C { object Login() => 1; object M() => Login(); }", null)]
    [InlineData(nameof(StepUpMinters), "class C { Task M(ITotpService t) => t.CreateStepUpTokenAsync(default, null, false); }", "C.M")]
    [InlineData(nameof(SessionCookieWriters), "class C { void M(HttpResponse r, SessionTokenPair s, OidcOptions o) => r.SetSessionCookies(s, o); }", "C.M")]
    [InlineData(nameof(SessionCookieWriters), "class C { void M(HttpResponse r, SessionTokenPair s, OidcOptions o) => SessionCookieExtensions.SetSessionCookies(r, s, o); }", "C.M")]
    [InlineData(nameof(SessionCookieWriters), "class C { void SetSessionCookies() { } void M() => SetSessionCookies(); }", null)]
    [InlineData(nameof(SessionCookieAppenders), "class C { void M(HttpResponse r, OidcOptions o) => r.Cookies.Append(o.Cookie.AccessTokenName, \"t\"); }", "C.M")]
    [InlineData(nameof(SessionCookieAppenders), "class C { void M(HttpResponse r, OidcOptions o) => r.Cookies.Append(o.Cookie.AccessTokenName, Missing.Token()); }", "C.M")]
    [InlineData(nameof(SessionCookieAppenders), "class C { void M(HttpResponse r) => r.Cookies.Append(SessionCookieExtensions.IsAuthenticatedCookieName, \"true\"); }", "C.M")]
    [InlineData(nameof(SessionCookieAppenders), "using static Nocturne.API.Extensions.SessionCookieExtensions;\nclass C { void M(HttpResponse r) => r.Cookies.Append(IsAuthenticatedCookieName, \"true\"); }", "C.M")]
    [InlineData(nameof(SessionCookieAppenders), "class C { void M(HttpResponse r, OidcOptions o) => r.Cookies.Append(o.Cookie.StateCookieName, \"s\"); }", null)]
    [InlineData(nameof(SessionCookieAppenders), "class C { void M(HttpResponse r, OidcOptions o) => r.Cookies.Delete(o.Cookie.RefreshTokenName); }", null)]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new SignInAdmission.Account(); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new Nocturne.API.Services.Auth.SignInAdmission.Invite(null); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "using static Nocturne.API.Services.Auth.SignInAdmission;\nclass C { object M() => new Invite((Guid?)null); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "using A = Nocturne.API.Services.Auth.SignInAdmission.Account;\nclass C { object M() => new A(); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "class C { SignInAdmission.Account M() => new(); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M(SignInAdmission.Invite i) => i with { TenantId = null }; }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new SecondFactorProof.CodeVerified(null!); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new TotpLoginResult(default, default, false); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new EnrolmentStanding.WithoutTenant(); }", "C.M")]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new EnrolmentStanding.Member(default); }", null)]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new SignInAdmission.Member(default); }", null)]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new EnrolmentMatch.Invite(null!); }", null)]
    [InlineData(nameof(TrustedClaimBuilders), "class C { object M() => new SecondFactorProof.Primary(null); }", null)]
    [InlineData(nameof(SignInAttempts), "class C { SignInAttempt M() => new(default, default, null!, null!, null!); }", "C.M")]
    [InlineData(nameof(SignInAttempts), "class C { object M(SignInAttempt a) => a with { SubjectId = default }; }", "C.M")]
    [InlineData(nameof(SignInAttempts), "class C { private readonly SignInCompletion _signIn = null!; }", "C._signIn")]
    [InlineData(nameof(SignInAttempts), "class C { C(SignInCompletion signIn) { } }", "C.C")]
    [InlineData(nameof(SignInAttempts), "using Module = Nocturne.API.Services.Auth.SignInCompletion;\nclass C { C(Module signIn) { } }", "C.C")]
    [InlineData(nameof(SignInAttempts), "class C { object M(OidcAuthService o) => o.CompleteLoginAsync(); }", "C.M")]
    [InlineData(nameof(SignInAttempts), "class C { void Apply(SignInOutcome o) { } void M(SignInOutcome o) => Apply(o); }", null)]
    public void FindsTheMemberDoingIt(string fence, string source, string? expected)
    {
        var found = Fences[fence].FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected is null ? [] : [$"src/X.cs: {expected}"]);
    }

    [Theory]
    [InlineData(nameof(LastLoginWriters), "class Elsewhere { Task M(ISubjectService s) => s.UpdateLastLoginAsync(default); }")]
    [InlineData(nameof(SignInAttempts), "class Elsewhere { Task M(SignInCompletion m) => m.CompleteAsync(new SignInAttempt(default, default, null!, null!, null!)); }")]
    [InlineData(nameof(SignInAttempts), "class Elsewhere { Task M(IServiceProvider p) => p.GetRequiredService<SignInCompletion>().CompleteAsync(new(default, default, null!, null!, null!)); }")]
    public void AnUnlistedMemberIsReported(string fence, string source)
    {
        var elsewhere = new SourceFile(Api + "Controllers/V4/Elsewhere.cs", source);

        Fences[fence].Unlisted(elsewhere, Usings).Should().Equal(Api + "Controllers/V4/Elsewhere.cs: Elsewhere.M");
    }

    [Theory]
    [InlineData("class C { void M(Missing db, SubjectEntity s) => db.Entry(s).Property(x => x.LastLoginAt).CurrentValue = null; }")]
    [InlineData("class C { void M(Missing q) => q.SetProperty(x => (DateTime?)x.LastLoginAt, null); }")]
    [InlineData("class C { void M(Missing q) => q.SetColumn(x => x.LastLoginAt, null); }")]
    public void ALastLoginTheScanCannotBindIsReported(string source) =>
        Fences[nameof(LastLoginWriters)].FoundIn(new SourceFile("src/X.cs", source), Usings).Unbound.Should().NotBeEmpty();

    [Fact]
    public void ANameTheScanCannotBindIsReported() =>
        Fences[nameof(StepUpMinters)].FoundIn(new SourceFile("src/X.cs", "class C { object M(Missing m) => m.CreateStepUpTokenAsync(); }"))
            .Unbound.Should().ContainSingle();

    [Theory]
    [InlineData("class C { void M(HttpResponse r, Missing o) => r.Cookies.Append(o.AccessTokenName, \"t\"); }", true)]
    [InlineData("class C { void M(HttpResponse r) => r.Cookies.Append(IsAuthenticatedCookieName, \"true\"); }", true)]
    [InlineData("class C { void M(Missing r, OidcOptions o) => r.Append(o.Cookie.RefreshTokenName, \"t\"); }", true)]
    [InlineData("class C { void M(Missing r) => r.Append(r.RefreshTokenName, \"t\"); }", true)]
    [InlineData("class C { void M(HttpResponse r, Missing o) => r.Cookies.Delete(o.AccessTokenName); }", false)]
    [InlineData("class C { void M(HttpResponse r, Missing o) => r.Cookies.Append(o.StateCookieName, \"s\"); }", false)]
    public void ACookieAppendTheScanCannotBindIsReported(string source, bool expected)
    {
        var found = Fences[nameof(SessionCookieAppenders)].FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Members.Should().BeEmpty();
        found.Unbound.Should().Equal(expected ? ["src/X.cs: C.M"] : []);
    }
}
