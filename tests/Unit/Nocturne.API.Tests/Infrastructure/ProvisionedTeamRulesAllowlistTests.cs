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
/// all. The setting the policy reads (<see cref="FlagRuleRepository.ProvisionedTeamSetting"/>) is pinned the same way:
/// every mention of its name or its constant in code, so nothing but the one writer sets it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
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

    private const string Setting = FlagRuleRepository.ProvisionedTeamSetting;

    private const string SettingConstant = nameof(FlagRuleRepository.ProvisionedTeamSetting);

    private static readonly string[] SettingMentions =
    [
        // The constant itself.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/FlagRuleRepository.cs: FlagRuleRepository.ProvisionedTeamSetting",
        // The one writer: set_config(..., true), so it ends with the transaction.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/FlagRuleRepository.cs: FlagRuleRepository.SetProvisionedTeamAsync",
        // The policy reads it with current_setting and writes nothing.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261129145341_AddProvisionedTeamFlagRules.cs: AddProvisionedTeamFlagRules.Provisioned",
    ];

    private static readonly IReadOnlyList<string> Mentions = ScanSetting();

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

    [Fact]
    public void OnlyTheAllowlistNamesTheProvisionedTeamSetting()
    {
        Mentions.Except(SettingMentions).Should().BeEmpty(
            $"{Setting} admits writes to a kept team's rules; only FlagRuleRepository.SetProvisionedTeamAsync sets it");
    }

    [Fact]
    public void EverySettingMentionStillNamesIt()
    {
        SettingMentions.Except(Mentions).Should().BeEmpty("a stale entry would silently cover a future mention in that member");
    }

    [Theory]
    [InlineData("class C { Task M(Db db) => db.Run(\"SELECT set_config('app.provisioned_team_id', 'x', true)\"); }", "C.M")]
    [InlineData("class C { Task M(Db db, Guid t) => db.Run($\"SELECT set_config('app.provisioned_team_id', '{t}', true)\"); }", "C.M")]
    [InlineData("class C { const string S = \"\"\"current_setting('app.provisioned_team_id', true)\"\"\"; }", "C.S")]
    [InlineData("class C { Task M(Db db) => db.Run(\"SELECT set_config({0}, 'x', true)\", FlagRuleRepository.ProvisionedTeamSetting); }", "C.M")]
    [InlineData("class C { Task M(Db db) => db.Run(\"SELECT set_config({0}, 'x', true)\", ProvisionedTeamSetting); }", "C.M")]
    [InlineData("/// <see cref=\"ProvisionedTeamSetting\"/>\nclass C { void M() { } }", null)]
    [InlineData("class C { const string S = \"app.current_tenant_id\"; }", null)]
    public void FindsTheMemberThatNamesTheSetting(string source, string? expected)
    {
        var members = SettingMembers(CSharpSyntaxTree.ParseText(source));

        if (expected is null)
            members.Should().BeEmpty();
        else
            members.Should().Equal(expected);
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

    /// <summary>
    /// The member around every string that holds <see cref="Setting"/> (a literal, a raw literal or the text of an
    /// interpolated one) and every mention of <see cref="SettingConstant"/> by name. Doc comments are not code and are
    /// not read.
    /// </summary>
    private static List<string> SettingMembers(SyntaxTree syntax) =>
        syntax.GetRoot()
            .DescendantNodes()
            .Where(node => node switch
            {
                LiteralExpressionSyntax literal => literal.Token.ValueText.Contains(Setting, StringComparison.Ordinal),
                InterpolatedStringTextSyntax text => text.TextToken.ValueText.Contains(Setting, StringComparison.Ordinal),
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == SettingConstant,
                IdentifierNameSyntax name => name.Identifier.ValueText == SettingConstant && name.Parent is not MemberAccessExpressionSyntax,
                VariableDeclaratorSyntax declarator => declarator.Identifier.ValueText == SettingConstant,
                _ => false,
            })
            .Select(EnclosingMember.Of)
            .Distinct()
            .ToList();

    private static List<string> ScanSetting() =>
        ScannedTrees.SelectMany(RepoSources.Under)
            .Where(source => source.Text.Contains(Setting, StringComparison.Ordinal)
                || source.Text.Contains(SettingConstant, StringComparison.Ordinal))
            .SelectMany(source => SettingMembers(source.Tree).Select(member => $"{source.Path}: {member}"))
            .Distinct()
            .ToList();

    private static List<string> Scan() =>
        ScannedTrees.SelectMany(RepoSources.Under)
            .Where(source => source.Text.Contains(Method, StringComparison.Ordinal))
            .SelectMany(source => CallingMembers(source.Tree).Select(member => $"{source.Path}: {member}"))
            .ToList();
}
