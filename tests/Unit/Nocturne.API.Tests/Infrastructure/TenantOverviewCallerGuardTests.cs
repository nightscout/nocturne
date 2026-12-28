using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Authorization;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Identity;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <see cref="ITenantOverviewService"/> resolves each tenant as its subject's own login would, with no credential
/// scopes to bound it, so every type that injects or resolves it is pinned here with the gate that admits only such a
/// login, and the gate is checked in the type. A new caller is added here with its gate; without one it would hand a
/// token or a direct grant its subject's whole membership on every tenant.
/// </summary>
/// <remarks>
/// The gate is checked per type, not per call site: a pinned type passes while its gate appears anywhere in it, so a
/// new method of a pinned type that calls the service without going through that gate stays green. Review has to
/// catch that case.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class TenantOverviewCallerGuardTests
{
    private enum Gate
    {
        /// <summary>Calls <c>OverviewCredential.Admits</c> and refuses the credentials it refuses.</summary>
        OverviewCredential,

        /// <summary>
        /// Carries <c>[RequireInteractiveSession]</c> and nowhere <c>[OpenToRemoteSession]</c>, which admits the
        /// same credentials as <c>OverviewCredential</c>.
        /// </summary>
        InteractiveSession,

        /// <summary>
        /// Re-checks only an admission <c>HubAuthorizationState.GrantOverview</c> recorded, which only a type gated
        /// by <c>OverviewCredential.Admits</c> records.
        /// </summary>
        RecordedAdmission,
    }

    private static readonly Dictionary<string, (Gate Gate, string Reason)> Pinned = new()
    {
        ["src/API/Nocturne.API/Controllers/V4/Identity/MyTenantsController.cs: MyTenantsController"] =
            (Gate.OverviewCredential, "every overview read refuses through CrossTenantRefusal first"),
        ["src/API/Nocturne.API/Controllers/V4/Identity/OverviewAdmissionController.cs: OverviewAdmissionController"] =
            (Gate.OverviewCredential, "refuses before it lists the tenants"),
        ["src/API/Nocturne.API/Hubs/OverviewHub.cs: OverviewHub"] =
            (Gate.OverviewCredential, "refuses before it joins the groups"),
        ["src/API/Nocturne.API/Controllers/V4/Identity/FlagRulesController.cs: FlagRulesController"] =
            (Gate.InteractiveSession, "counts the people a rule applies to for the caller's own login"),
        ["src/API/Nocturne.API/Hubs/HubCredentialVerifier.cs: HubCredentialVerifier"] =
            (Gate.RecordedAdmission, "re-checks an overview connection the hub admitted"),
    };

    private static readonly AllowlistFence Callers = new(
        "a type that injects or resolves ITenantOverviewService hands its caller's whole membership to whoever its gate admits",
        Pinned.Keys,
        ReachingTheService);

    /// <summary>The pinned types whose source does not carry the gate they are pinned with.</summary>
    private static readonly Lazy<IReadOnlyList<string>> Ungated = new(() =>
    [
        .. RepoSources.Src.SelectMany(source => TypesIn(source)
            .Where(type => Pinned.TryGetValue(Site(source.Path, type), out var pin) && !Carries(RepoCompilation.Under("src"), type, pin.Gate))
            .Select(type => Site(source.Path, type))),
    ]);

    private static readonly AllowlistFence Recorders = new(
        "HubCredentialVerifier re-checks only what was recorded, so the recorder must have admitted it",
        Pinned.Where(pin => pin.Value.Gate == Gate.OverviewCredential).Select(pin => pin.Key),
        (compilation, source) => AsTypes(
            source,
            compilation.MembersUsing(
                source,
                [nameof(HubAuthorizationState.GrantOverview)],
                symbol => symbol.IsMember(typeof(HubAuthorizationState), nameof(HubAuthorizationState.GrantOverview)))));

    [Fact]
    public void EveryTypeThatReachesTheOverviewServiceIsPinned() =>
        Callers.ShouldAdmitOnlyTheListed("pin it here with the gate that admits only a subject's own login");

    [Fact]
    public void EveryPinnedTypeStillReachesTheOverviewService() => Callers.ShouldHaveNoStaleEntry();

    [Fact]
    public void EveryPinnedTypeCarriesItsGate() =>
        Ungated.Value.Should().BeEmpty("a pinned type without its gate hands a token or a grant its subject's whole membership");

    [Fact]
    public void OnlyATypeGatedByOverviewCredentialRecordsAnOverviewAdmission() => Recorders.ShouldAdmitOnlyTheListed();

    private const string Usings = """
        global using Microsoft.AspNetCore.SignalR;
        global using Nocturne.API.Authorization;
        global using Nocturne.API.Hubs;
        global using Nocturne.API.Services.Identity;
        global using Nocturne.Core.Contracts.Multitenancy;
        """;

    [Theory]
    [InlineData("class C { C(ITenantOverviewService s) { } }", true)]
    [InlineData("class C { object M(IServiceProvider p) => p.GetRequiredService<ITenantOverviewService>(); }", true)]
    [InlineData("using S = Nocturne.API.Services.Identity.ITenantOverviewService;\nclass C { C(S s) { } }", true)]
    [InlineData("class C { C(TenantOverviewService s) { } }", true)]
    [InlineData("class Base(object o) { public object O => o; } class C(IServiceProvider p) : Base(p.GetRequiredService<ITenantOverviewService>()) { }", true)]
    [InlineData("class TenantOverviewService { } class C { C(ITenantOverviewService s) { } }", true)]
    [InlineData("class C { int M(TenantOverviewItem a) => TenantOverviewService.CompareForDisplay(a, a); }", false)]
    [InlineData("class C : ITenantOverviewService { }", false)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddScoped<ITenantOverviewService, TenantOverviewService>(); }", false)]
    [InlineData("namespace Mine { interface ITenantOverviewService; class C { C(ITenantOverviewService s) { } } }", false)]
    public void FindsTheTypeThatReachesTheService(string source, bool expected)
    {
        var found = Callers.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected ? ["src/X.cs: C"] : []);
    }

    [Theory]
    [InlineData("class C { void M(HubCallerContext c, OverviewGrant g) => HubAuthorizationState.GrantOverview(c, g); }")]
    [InlineData("using static Nocturne.API.Hubs.HubAuthorizationState;\nclass C { void M(HubCallerContext c, OverviewGrant g) => GrantOverview(c, g); }")]
    public void FindsTheTypeThatRecordsAnAdmission(string source) =>
        Recorders.Unlisted(new SourceFile("src/X.cs", source), Usings).Should().Equal("src/X.cs: C");

    [Theory]
    [InlineData(nameof(Gate.OverviewCredential), "class C { object M(AuthContext a) => OverviewCredential.Admits(a); }", true)]
    [InlineData(nameof(Gate.OverviewCredential), "using static Nocturne.API.Authorization.OverviewCredential;\nclass C { object M(AuthContext a) => Admits(a); }", true)]
    [InlineData(nameof(Gate.OverviewCredential), "class OverviewCredential { public static bool Admits(object o) => true; } class C { bool M() => OverviewCredential.Admits(1); }", false)]
    [InlineData(nameof(Gate.InteractiveSession), "[RequireInteractiveSession] class C { }", true)]
    [InlineData(nameof(Gate.InteractiveSession), "using Own = Nocturne.API.Authorization.RequireInteractiveSessionAttribute;\n[Own] class C { }", true)]
    [InlineData(nameof(Gate.InteractiveSession), "[RequireInteractiveSession] class C { [OpenToRemoteSession(default)] void M() { } }", false)]
    [InlineData(nameof(Gate.InteractiveSession), "using Open = Nocturne.API.Authorization.OpenToRemoteSessionAttribute;\n[RequireInteractiveSession] class C { [Open(default)] void M() { } }", false)]
    [InlineData(nameof(Gate.InteractiveSession), "class C { }", false)]
    public void ReadsTheGateOfAType(string gate, string source, bool expected)
    {
        var file = new SourceFile("src/X.cs", source);

        Carries(RepoCompilation.BesideTheApi(file, Usings + "global using Nocturne.Core.Models.Authorization;"), TypesIn(file).Last(), Enum.Parse<Gate>(gate))
            .Should().Be(expected);
    }

    /// <summary>
    /// The outermost types that name the service or its implementation, but for the implementation's own
    /// parts, the DI registration and a call of one of its static helpers, which name it without reaching it.
    /// </summary>
    private static MemberUses ReachingTheService(CSharpCompilation compilation, SourceFile source)
    {
        var model = compilation.GetSemanticModel(source.Tree);
        var named = compilation.MembersNaming(
            source,
            [typeof(ITenantOverviewService), typeof(TenantOverviewService)],
            name => IsRegistration(name) || IsStaticReceiver(name) ? ""
                : name.Ancestors().OfType<TypeDeclarationSyntax>().LastOrDefault() is not { } outermost ? EnclosingMember.Of(name)
                : model.GetDeclaredSymbol(outermost).Is(typeof(TenantOverviewService)) ? ""
                : outermost.Identifier.ValueText);

        return new([.. named.Members.Where(member => !member.EndsWith(": ", StringComparison.Ordinal))], named.Unbound);
    }

    private static bool IsStaticReceiver(SyntaxNode name) =>
        name is SimpleNameSyntax simple && simple.Operand() is var type && type.Parent is MemberAccessExpressionSyntax access && access.Expression == type;

    private static bool IsRegistration(SyntaxNode name) =>
        name.Parent is TypeArgumentListSyntax { Parent: GenericNameSyntax generic }
        && generic.Identifier.ValueText.StartsWith("Add", StringComparison.Ordinal);

    private static MemberUses AsTypes(SourceFile source, MemberUses members) => new(
        [.. members.Members.Select(member => $"{source.Path}: {member[(source.Path.Length + 2)..].Split('.')[0]}").Distinct()],
        members.Unbound);

    private static IEnumerable<TypeDeclarationSyntax> TypesIn(SourceFile source) =>
        source.Tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Where(type => !type.Ancestors().OfType<TypeDeclarationSyntax>().Any());

    private static string Site(string path, TypeDeclarationSyntax type) => $"{path}: {type.Identifier.ValueText}";

    private static bool Carries(CSharpCompilation compilation, TypeDeclarationSyntax type, Gate gate)
    {
        var model = compilation.GetSemanticModel(type.SyntaxTree);
        return gate switch
        {
            Gate.OverviewCredential => type.DescendantNodes().OfType<SimpleNameSyntax>().Any(name =>
                name.Identifier.ValueText == nameof(OverviewCredential.Admits)
                && model.BoundLoosely(name).IsMember(typeof(OverviewCredential), nameof(OverviewCredential.Admits))),
            Gate.InteractiveSession =>
                type.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => Is(attribute, typeof(RequireInteractiveSessionAttribute)))
                && !type.DescendantNodesAndSelf().OfType<AttributeSyntax>().Any(attribute => Is(attribute, typeof(OpenToRemoteSessionAttribute))),
            Gate.RecordedAdmission => true,
            _ => false,
        };

        bool Is(AttributeSyntax attribute, Type gated) => model.GetTypeInfo(attribute).Type.Is(gated);
    }
}
