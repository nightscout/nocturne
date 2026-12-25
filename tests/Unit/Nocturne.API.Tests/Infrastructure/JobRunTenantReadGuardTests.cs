using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A per-tenant or on-request job reads its row's tenant through <c>JobRun.RequiredTenant</c>. A read
/// of <c>run.Tenant</c> in any spelling (<c>run.Tenant!</c>, <c>run.Tenant?.</c>, <c>run.Tenant.X</c>)
/// skips the check that names the platform row the job cannot run for; the last compiles in the API,
/// where CS8602 is a warning. No job reads <c>run.Tenant</c> today, so the guard has no allowlist: a
/// Platform job that must ask whether its row has a tenant is listed here with its reason.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class JobRunTenantReadGuardTests
{
    [Fact]
    public void No_source_reads_a_runs_Tenant()
    {
        var offenders = RepoSources.Under("src")
            .SelectMany(file => TenantReads(file.Tree)
                .Select(node => $"{file.Path}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"))
            .ToList();

        offenders.Should().BeEmpty("a per-tenant job reads run.RequiredTenant, which throws for a platform row");
    }

    [Theory]
    [InlineData("class C { object M(JobRun run) => run.Tenant!.TenantId; }", true)]
    [InlineData("class C { object? M(JobRun run) => run.Tenant?.Slug; }", true)]
    [InlineData("class C { object M(JobRun run) { var id = run.Tenant.TenantId; return id; } }", true)]
    [InlineData("class C { object? M(JobRun? run) => run?.Tenant; }", true)]
    [InlineData("class C { object M(JobRun run) => run.RequiredTenant.TenantId; }", false)]
    [InlineData("class C { object M(JobRun run) => run.Services; }", false)]
    [InlineData("class C { object M(Other other) => other.Tenant; }", false)]
    [InlineData("class C { object M(JobRun run) { // run.Tenant!.TenantId\n return 1; } }", false)]
    [InlineData("class C { string M => \"run.Tenant!.TenantId\"; }", false)]
    public void TheGuardSeesEachSpellingOfTheRead(string source, bool expected) =>
        TenantReads(CSharpSyntaxTree.ParseText(source)).Any().Should().Be(expected);

    private static IEnumerable<SyntaxNode> TenantReads(SyntaxTree tree)
    {
        var nodes = tree.GetRoot().DescendantNodes();
        return nodes.OfType<MemberAccessExpressionSyntax>()
            .Where(access => access.Name.Identifier.ValueText == "Tenant"
                && access.Expression is IdentifierNameSyntax { Identifier.ValueText: "run" })
            .Cast<SyntaxNode>()
            .Concat(nodes.OfType<ConditionalAccessExpressionSyntax>()
                .Where(access => access.Expression is IdentifierNameSyntax { Identifier.ValueText: "run" }
                    && access.WhenNotNull is MemberBindingExpressionSyntax { Name.Identifier.ValueText: "Tenant" }));
    }
}
