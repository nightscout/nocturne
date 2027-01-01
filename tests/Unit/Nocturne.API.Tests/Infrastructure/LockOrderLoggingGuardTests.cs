using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A context refuses a lock out of order unless its options say to log it (<c>LockOrder</c>), so a deployment
/// that builds options without saying so fails a write where it would only have logged. Every member under
/// <c>src</c> that builds the options of a <c>NocturneDbContext</c> calls <c>LogLocksOutOfOrder</c>.
/// </summary>
/// <remarks>
/// It counts calls in a member and does not see whether one is conditional, as the runtime pool's is:
/// <c>ServiceProviderValidationTests</c> asserts what the real registrations give.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class LockOrderLoggingGuardTests
{
    [Fact]
    public void Every_member_that_builds_context_options_says_to_log_a_lock_out_of_order()
    {
        RepoSources.Src
            .SelectMany(file => Silent(file.Tree).Select(member => $"{file.Path}: {member}"))
            .Should().BeEmpty("a context built there throws on a lock out of order in production");
    }

    [Fact]
    public void The_guard_sees_the_runtime_pool_and_the_startup_membership_check()
    {
        var members = RepoSources.Src.SelectMany(file => Builders(file.Tree)).Select(EnclosingMember.Of).ToList();

        members.Should().Contain("ServiceCollectionExtensions.AddPostgreSqlInfrastructure");
        members.Should().Contain("DatabaseInitializationExtensions.ReconcileMembershipReasonsAsync");
    }

    [Theory]
    [InlineData("class C { void M() { var b = new DbContextOptionsBuilder<NocturneDbContext>(); } }", true)]
    [InlineData("class C { void M() { DbContextOptionsBuilder<NocturneDbContext> b = new(); } }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddDbContextFactory<NocturneDbContext>(o => o.UseNpgsql(c)); }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddPooledDbContextFactory<NocturneDbContext>(o => { }); }", true)]
    [InlineData("class C { void M() { var b = new DbContextOptionsBuilder<NocturneDbContext>(); b.LogLocksOutOfOrder(l); } }", false)]
    [InlineData("class C { void M(DbContextOptionsBuilder<NocturneDbContext> b) { } }", false)]
    [InlineData("class C { void M(DbContextOptions<NocturneDbContext> o) { var b = new DbContextOptionsBuilder<NocturneDbContext>(o); } }", false)]
    [InlineData("class C { void M(DbContextOptions<NocturneDbContext> o) { DbContextOptionsBuilder<NocturneDbContext> b = new(o); } }", false)]
    [InlineData("class C { void M() { var b = new DbContextOptionsBuilder<NocturneDbContext>(new DbContextOptions<NocturneDbContext>()); } }", true)]
    public void Detects_options_built_without_it(string source, bool expected) =>
        Silent(CSharpSyntaxTree.ParseText(source)).Any().Should().Be(expected);

    private static IEnumerable<string> Silent(SyntaxTree tree)
    {
        var logging = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "LogLocksOutOfOrder" })
            .Select(EnclosingMember.Of)
            .ToLookup(member => member);
        return Builders(tree).Select(EnclosingMember.Of)
            .GroupBy(member => member)
            .Where(builders => logging[builders.Key].Count() < builders.Count())
            .Select(builders => builders.Key);
    }

    /// <summary>
    /// Each <c>new</c> of the options builder but one that copies options it was given, which keep what they say, and each <c>AddDbContext</c>, <c>AddDbContextFactory</c> or pooled
    /// registration of the context.
    /// </summary>
    private static IEnumerable<SyntaxNode> Builders(SyntaxTree tree)
    {
        var nodes = tree.GetRoot().DescendantNodes().ToList();
        return nodes.OfType<ObjectCreationExpressionSyntax>().Where(creation => IsBuilder(creation.Type) && !CopiesOptions(creation))
            .Cast<SyntaxNode>()
            .Concat(nodes.OfType<ImplicitObjectCreationExpressionSyntax>().Where(creation =>
                creation.Parent?.Parent?.Parent is VariableDeclarationSyntax declaration && IsBuilder(declaration.Type) && !CopiesOptions(creation)))
            .Concat(nodes.OfType<InvocationExpressionSyntax>().Where(call =>
                call.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax name }
                && name.Identifier.ValueText.StartsWith("Add", StringComparison.Ordinal)
                && name.Identifier.ValueText.Contains("DbContext", StringComparison.Ordinal)
                && OfTheContext(name)));
    }

    private static bool CopiesOptions(BaseObjectCreationExpressionSyntax creation) =>
        creation.ArgumentList?.Arguments is [{ Expression: IdentifierNameSyntax }];

    private static bool IsBuilder(TypeSyntax type) =>
        type is GenericNameSyntax { Identifier.ValueText: "DbContextOptionsBuilder" } generic && OfTheContext(generic);

    private static bool OfTheContext(GenericNameSyntax name) =>
        name.TypeArgumentList.Arguments.Any(argument => argument.ToString() == "NocturneDbContext");
}
