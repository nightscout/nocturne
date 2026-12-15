namespace Nocturne.API.Tests.Infrastructure;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class SymbolMatchingTests
{
    private const string Support = """
        namespace Target { class Built { } }
        namespace Elsewhere { class Built { } }
        """;

    [Theory]
    [InlineData("class C { object M() => new Target.Built(); }")]
    [InlineData("using B = Target.Built;\nclass C { object M() => new B(); }")]
    [InlineData("class C { object M() { Target.Built b = new(); return b; } }")]
    [InlineData("class C { object M() => new global::Target.Built(); }")]
    public void A_construction_counts_however_the_type_is_spelt(string source)
    {
        var uses = Constructing(source);

        uses.Unbound.Should().BeEmpty();
        uses.Members.Should().Equal(": C.M");
    }

    [Fact]
    public void A_type_of_the_same_name_elsewhere_is_not_the_type() =>
        Constructing("using Elsewhere;\nclass C { object M() => new Built(); }").Members.Should().BeEmpty();

    [Fact]
    public void A_construction_the_model_cannot_bind_is_reported() =>
        Constructing("class C { object M() => new Missing(); }").Unbound.Should().ContainSingle();

    private static MemberUses Constructing(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return compilation.MembersConstructing(RepoCompilation.SnippetTree(compilation), type => type.ToDisplayString() == "Target.Built");
    }
}
