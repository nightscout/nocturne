using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <see cref="FlagRuleRepository.LockProvisionedRulesAsync"/> writes the rules of a team with no manager's say, so it is
/// limited to the members listed here, each with the reason the team it writes is one the instance keeps itself. The
/// database admits the writes only for a team a demo host names as its clinic; this keeps a second caller from leaning
/// on that. An entry names the file and the member the call sits in. A new caller is added here deliberately or not at
/// all.
/// </summary>
[Trait("Category", "Unit")]
public class ProvisionedTeamRulesAllowlistTests
{
    private const string Method = nameof(FlagRuleRepository.LockProvisionedRulesAsync);

    private static readonly string[] ScannedTrees = ["src"];

    private static readonly string[] Allowed =
    [
        // The demo provision seeds the rules of the clinic's team, which it made and names in the host's config, under
        // the clinic lock.
        "src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.ProvisionClinicHeldAsync",
    ];

    private static readonly IReadOnlyList<string> Callers = Scan();

    [Fact]
    public void OnlyTheAllowlistWritesAProvisionedTeamsRules()
    {
        Callers.Except(Allowed).Should().BeEmpty(
            $"{Method} writes a team's rules with no manager's say; allowlist a new caller here deliberately");
    }

    [Fact]
    public void EveryAllowlistEntryStillCallsIt()
    {
        Allowed.Except(Callers).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Theory]
    [InlineData("class C { Task M(DbUnitOfWork u) => FlagRuleRepository.LockProvisionedRulesAsync(u, id, rules, ct); }", "C.M")]
    [InlineData("class C { Task M() => Run(async (u, t) => await FlagRuleRepository.LockProvisionedRulesAsync(u, id, rules, t)); }", "C.M")]
    [InlineData("class C { void M() => Use(LockProvisionedRulesAsync); }", "C.M")]
    [InlineData("class C { Task M() => rules.CreateForTeamAsync(team, caller, draft, ct); }", null)]
    public void FindsTheCallingMember(string source, string? expected)
    {
        var members = CallingMembers(CSharpSyntaxTree.ParseText(source));

        if (expected is null)
            members.Should().BeEmpty();
        else
            members.Should().Equal(expected);
    }

    /// <summary>The member around every mention of <see cref="Method"/> by name, a lambda counting as the member it is written in.</summary>
    private static List<string> CallingMembers(SyntaxTree syntax) =>
        syntax.GetRoot()
            .DescendantNodes()
            .Where(node => node switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == Method,
                IdentifierNameSyntax name => name.Identifier.ValueText == Method && name.Parent is not MemberAccessExpressionSyntax,
                _ => false,
            })
            .Select(EnclosingMember.Of)
            .Distinct()
            .ToList();

    private static List<string> Scan() =>
        ScannedTrees.SelectMany(RepoSources.Under)
            .Where(source => source.Text.Contains(Method, StringComparison.Ordinal))
            .SelectMany(source => CallingMembers(source.Tree).Select(member => $"{source.Path}: {member}"))
            .ToList();
}
