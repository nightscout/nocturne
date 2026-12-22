using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Validators;

/// <summary>
/// A <c>RuleForEach</c> that runs a child validator over its items also refuses a null item with
/// <c>NotNull()</c> or <c>NotEmpty()</c>: FluentValidation skips the child validator for a null, so without
/// one the null passes.
/// </summary>
/// <remarks>
/// The scan reads one call chain at a time. It does not see child rules given through
/// <c>RuleFor(...).ForEach(...)</c>, or a list with no <c>RuleForEach</c>, which
/// <see cref="V4.NullItemInBodyGuardTests"/> finds in the V4 bodies.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NullItemRuleGuardTests
{
    private static readonly HashSet<string> ChildRules =
        ["SetValidator", "SetAsyncValidator", "SetInheritanceValidator", "ChildRules"];

    private static readonly HashSet<string> NullRules = ["NotNull", "NotEmpty"];

    private static readonly Lazy<IReadOnlyList<ItemRule>> Repository = new(() =>
        [.. RepoSources.Src
            .Where(file => file.Text.Contains("RuleForEach", StringComparison.Ordinal))
            .SelectMany(file => ItemRulesIn(file.Tree))]);

    [Fact]
    public void ARuleWithAChildValidatorRefusesANullItem()
    {
        var offenders = Repository.Value.Where(rule => !rule.RefusesNull).Select(rule => rule.Place);

        string.Join(Environment.NewLine, offenders).Should().BeEmpty(
            "a null item passes a child validator; add NotNull() to the RuleForEach");
    }

    [Fact]
    public void TheScanSeesTheRules()
    {
        Repository.Value.Should().HaveCountGreaterThan(8,
            "finding few means the scan stopped matching and the guard passes vacuously");
    }

    [Theory]
    [InlineData("RuleForEach(x => x.Items).SetValidator(new ItemValidator());", false)]
    [InlineData("RuleForEach(x => x.Items).SetValidator(new ItemValidator()).When(x => x.On);", false)]
    [InlineData("RuleForEach(x => x.Items).ChildRules(item => item.RuleFor(i => i.Name).NotNull());", false)]
    [InlineData("this.RuleForEach(x => x.Items).SetValidator(new ItemValidator());", false)]
    [InlineData("RuleFor(x => x.Items).NotNull(); RuleForEach(x => x.Items).SetValidator(new ItemValidator());", false)]
    [InlineData("RuleForEach(x => x.Items).NotNull().SetValidator(new ItemValidator());", true)]
    [InlineData("RuleForEach(x => x.Items).SetValidator(new ItemValidator()).NotNull();", true)]
    [InlineData("RuleForEach(x => x.Items).NotEmpty().ChildRules(item => { });", true)]
    public void AChildValidatorWithNoNullRuleIsFound(string rules, bool refusesNull)
    {
        ItemRulesIn(Validator(rules)).Should().ContainSingle().Which.RefusesNull.Should().Be(refusesNull);
    }

    [Fact]
    public void ARuleInsideChildRulesIsJudgedOnItsOwn()
    {
        var rules = ItemRulesIn(Validator(
            "RuleForEach(x => x.Items).NotNull().ChildRules(item => item.RuleForEach(i => i.Parts).SetValidator(new PartValidator()));"));

        rules.Select(rule => rule.RefusesNull).Should().Equal(true, false);
    }

    [Fact]
    public void ARuleWithNoChildValidatorIsLeftAlone()
    {
        ItemRulesIn(Validator("RuleForEach(x => x.Names).MaximumLength(5);")).Should().BeEmpty();
    }

    private static SyntaxTree Validator(string rules) =>
        CSharpSyntaxTree.ParseText($"class V : AbstractValidator<Body> {{ public V() {{ {rules} }} }}");

    private static IEnumerable<ItemRule> ItemRulesIn(SyntaxTree tree) =>
        from call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
        where NameOf(call.Expression) == "RuleForEach"
        let chained = CallsAfter(call).ToHashSet(StringComparer.Ordinal)
        where chained.Overlaps(ChildRules)
        select new ItemRule(
            $"{tree.FilePath}:{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}",
            chained.Overlaps(NullRules));

    /// <summary>The names of the calls chained onto <paramref name="call"/>, not those inside their arguments.</summary>
    private static IEnumerable<string> CallsAfter(InvocationExpressionSyntax call)
    {
        while (call.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } member)
        {
            yield return member.Name.Identifier.ValueText;
            call = next;
        }
    }

    private static string? NameOf(ExpressionSyntax expression) => expression switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        _ => null,
    };

    private sealed record ItemRule(string Place, bool RefusesNull);
}
