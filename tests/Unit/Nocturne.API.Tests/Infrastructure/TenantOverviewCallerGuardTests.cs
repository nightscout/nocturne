using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
    private const string Service = nameof(ITenantOverviewService);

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

    private static readonly IReadOnlyList<(string Site, TypeDeclarationSyntax Type)> Callers = Scan();

    [Fact]
    public void EveryTypeThatReachesTheOverviewServiceIsPinned()
    {
        Callers.Select(c => c.Site).Distinct().Except(Pinned.Keys).Should().BeEmpty(
            "a type that injects or resolves ITenantOverviewService is pinned here with the gate that admits only a subject's own login");
    }

    [Fact]
    public void EveryPinnedTypeStillReachesTheOverviewService()
    {
        Pinned.Keys.Except(Callers.Select(c => c.Site)).Should().BeEmpty("a stale entry would silently cover a future caller");
    }

    [Fact]
    public void EveryPinnedTypeCarriesItsGate()
    {
        var types = Callers.GroupBy(c => c.Site).ToDictionary(g => g.Key, g => g.First().Type);
        foreach (var (site, (gate, _)) in Pinned)
        {
            types.Should().ContainKey(site);
            var type = types[site];
            switch (gate)
            {
                case Gate.OverviewCredential:
                    CallsAdmits(type).Should().BeTrue($"{site} is pinned as gated by OverviewCredential.Admits");
                    break;
                case Gate.InteractiveSession:
                    HasAttribute(type, "RequireInteractiveSession").Should().BeTrue($"{site} is pinned as gated by [RequireInteractiveSession]");
                    type.DescendantNodesAndSelf().OfType<AttributeSyntax>().Any(a => Named(a, "OpenToRemoteSession"))
                        .Should().BeFalse($"[OpenToRemoteSession] on {site} admits a credential OverviewCredential refuses");
                    break;
                case Gate.RecordedAdmission:
                    break;
            }
        }
    }

    [Fact]
    public void OnlyATypeGatedByOverviewCredentialRecordsAnOverviewAdmission()
    {
        var recorders = RepoSources.Under("src")
            .Where(source => source.Text.Contains("GrantOverview", StringComparison.Ordinal))
            .SelectMany(source => source.Tree.GetRoot().DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GrantOverview" })
                .Select(call => Site(source.Path, call)))
            .Distinct()
            .ToList();

        recorders.Should().NotBeEmpty();
        recorders.Should().OnlyContain(
            site => Pinned.ContainsKey(site) && Pinned[site].Gate == Gate.OverviewCredential,
            "HubCredentialVerifier re-checks only what was recorded, so the recorder must have admitted it");
    }

    private static List<(string Site, TypeDeclarationSyntax Type)> Scan() =>
        RepoSources.Under("src")
            .Where(source => source.Text.Contains(Service, StringComparison.Ordinal))
            .SelectMany(source => source.Tree.GetRoot().DescendantNodes()
                .OfType<IdentifierNameSyntax>()
                .Where(name => name.Identifier.ValueText == Service && !IsDeclarationOrRegistration(name))
                .Select(name => (Site(source.Path, name), name.Ancestors().OfType<TypeDeclarationSyntax>().Last())))
            .ToList();

    /// <summary>The implementation's base list and the DI registration name the service without reaching it.</summary>
    private static bool IsDeclarationOrRegistration(IdentifierNameSyntax name) =>
        name.Parent is SimpleBaseTypeSyntax
        || name.Parent is TypeArgumentListSyntax { Parent: GenericNameSyntax generic }
            && generic.Identifier.ValueText.StartsWith("Add", StringComparison.Ordinal);

    private static string Site(string path, SyntaxNode node) =>
        $"{path}: {node.Ancestors().OfType<TypeDeclarationSyntax>().Last().Identifier.ValueText}";

    private static bool CallsAdmits(TypeDeclarationSyntax type) =>
        type.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(access =>
            access.Name.Identifier.ValueText == "Admits"
            && access.Expression is IdentifierNameSyntax { Identifier.ValueText: "OverviewCredential" });

    private static bool HasAttribute(TypeDeclarationSyntax type, string name) =>
        type.AttributeLists.SelectMany(list => list.Attributes).Any(a => Named(a, name));

    private static bool Named(AttributeSyntax attribute, string name) =>
        attribute.Name.ToString() is var written && (written == name || written == name + "Attribute");
}
