using Microsoft.CodeAnalysis.CSharp;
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

    private static readonly string[] Allowed =
    [
        // The demo provision seeds the rules of the clinic's team, which it made and names in the host's config, under
        // the clinic lock.
        "src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.ProvisionClinicHeldAsync",
    ];

    private static readonly AllowlistFence Callers = new(
        $"{Method} writes a team's rules with no manager's say", Allowed, AllowlistFence.Using(typeof(FlagRuleRepository), Method));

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

    private static readonly AllowlistFence Mentions = new(
        $"{Setting} admits writes to a kept team's rules; only FlagRuleRepository.SetProvisionedTeamAsync sets it",
        SettingMentions,
        NamingTheSetting);

    [Fact]
    public void OnlyTheAllowlistWritesAProvisionedTeamsRules() => Callers.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryAllowlistEntryStillCallsIt() => Callers.ShouldHaveNoStaleEntry();

    [Fact]
    public void OnlyTheAllowlistNamesTheProvisionedTeamSetting() => Mentions.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EverySettingMentionStillNamesIt() => Mentions.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("class C { string M() => \"SELECT set_config('app.provisioned_team_id', 'x', true)\"; }", "C.M")]
    [InlineData("class C { string M(Guid t) => $\"SELECT set_config('app.provisioned_team_id', '{t}', true)\"; }", "C.M")]
    [InlineData("class C { const string S = \"\"\"current_setting('app.provisioned_team_id', true)\"\"\"; }", "C.S")]
    [InlineData("class C { string M() => \"app.provisioned\" + \"_team_id\"; }", "C.M")]
    [InlineData("class C { string M() => FlagRuleRepository.ProvisionedTeamSetting; }", "C.M")]
    [InlineData("using static Nocturne.Infrastructure.Data.Repositories.FlagRuleRepository;\nclass C { string M() => ProvisionedTeamSetting; }", "C.M")]
    [InlineData("using F = Nocturne.Infrastructure.Data.Repositories.FlagRuleRepository;\nclass C { string M() => F.ProvisionedTeamSetting; }", "C.M")]
    [InlineData("/// <see cref=\"FlagRuleRepository.ProvisionedTeamSetting\"/>\nclass C { void M() { } }", null)]
    [InlineData("class C { const string S = \"app.current_tenant_id\"; }", null)]
    [InlineData("class Other { public const string ProvisionedTeamSetting = \"x\"; } class C { string M() => Other.ProvisionedTeamSetting; }", null)]
    public void FindsTheMemberThatNamesTheSetting(string source, string? expected) => Finds(Mentions, source, expected);

    [Theory]
    [InlineData("class C { object M(DbUnitOfWork u) => FlagRuleRepository.LockProvisionedRulesAsync(u); }", "C.M")]
    [InlineData("using static Nocturne.Infrastructure.Data.Repositories.FlagRuleRepository;\nclass C { object M(DbUnitOfWork u) => LockProvisionedRulesAsync(u); }", "C.M")]
    [InlineData("using F = Nocturne.Infrastructure.Data.Repositories.FlagRuleRepository;\nclass C { void Use(Delegate d) { } void M() => Use(F.LockProvisionedRulesAsync); }", "C.M")]
    [InlineData("class C { object M(FlagRuleRepository rules) => rules.CreateForTeamAsync(); }", null)]
    [InlineData("class Other { public void LockProvisionedRulesAsync() { } } class C { void M(Other o) => o.LockProvisionedRulesAsync(); }", null)]
    public void FindsTheCallingMember(string source, string? expected) => Finds(Callers, source, expected);

    private static void Finds(AllowlistFence fence, string source, string? expected)
    {
        var found = fence.FoundIn(
            new SourceFile("src/X.cs", source), "global using Nocturne.Infrastructure.Data; global using Nocturne.Infrastructure.Data.Repositories;");

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected is null ? [] : [$"src/X.cs: {expected}"]);
    }

    /// <summary>
    /// The members around every string that holds <see cref="Setting"/>, a concatenation read as one, the
    /// declaration of its constant and every use of it. Doc comments are not code and are not read.
    /// </summary>
    private static MemberUses NamingTheSetting(CSharpCompilation compilation, SourceFile source)
    {
        var inStrings = SqlLiterals.In(source.Tree)
            .Where(literal => literal.Text.Contains(Setting, StringComparison.Ordinal))
            .Select(literal => $"{source.Path}: {EnclosingMember.Of(literal.Node)}");

        return MemberUses.Of(
        [
            compilation.MembersUsing(source, [SettingConstant], symbol => symbol.IsMember(typeof(FlagRuleRepository), SettingConstant)),
            new MemberUses([.. inStrings], []),
        ]);
    }
}
