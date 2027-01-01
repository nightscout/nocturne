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

    [Theory]
    [InlineData("class C { object M() => Built(); }", true)]
    [InlineData("class C { object M() => \\u0042uilt(); }", true)]
    [InlineData("class C { object M() => \\U00000042uilt(); }", true)]
    [InlineData("class C { object M() => Other(); }", false)]
    public void A_name_written_with_an_escape_may_be_any_name(string source, bool expected) =>
        new SourceFile("src/X.cs", source).MayName(["Built"]).Should().Be(expected);

    private const string Row = "class Row { public int Value; public Row Next = null!; } ";

    [Theory]
    [InlineData("class C { void M(Row r) => r.Value = 1; }", true, true)]
    [InlineData("class C { object M() => new Row { Value = 1 }; }", true, false)]
    [InlineData("class C { Row M() => new() { Value = 1 }; }", true, false)]
    [InlineData("class C { object M() => new Row { Next = { Value = 1 } }; }", true, true)]
    [InlineData("class C { int M(Row r) => r.Value; }", false, false)]
    public void A_write_counts_and_a_creation_only_where_it_is_asked_for(string source, bool counted, bool countedWithoutCreations)
    {
        Writing(source, creations: true).Members.Should().Equal(counted ? ["src/X.cs: C.M"] : []);
        Writing(source, creations: false).Members.Should().Equal(countedWithoutCreations ? ["src/X.cs: C.M"] : []);
    }

    [Theory]
    [InlineData("class C { void M(Missing r) => r.Value = 1; }", true)]
    [InlineData("class C { void M(Missing q) => q.SetProperty(r => r.Value, 1); }", true)]
    [InlineData("class C { object M(Missing r) => r.Value; }", false)]
    [InlineData("class C { void M(Missing q) => q.OrderBy(r => r.Value); }", false)]
    public void A_name_the_model_cannot_bind_is_reported_and_a_read_only_where_it_is_asked_for(string source, bool written)
    {
        Writing(source).Unbound.Should().ContainSingle();
        Writing(source, unboundReads: false).Unbound.Should().HaveCount(written ? 1 : 0);
    }

    private static MemberUses Writing(string source, bool creations = true, bool unboundReads = true)
    {
        var file = new SourceFile("src/X.cs", Row + source);
        return RepoCompilation.BesideTheApi(file).MembersWriting(file, ["Value"], symbol => symbol.ContainingType.Name == "Row", creations, unboundReads);
    }

    private static MemberUses Constructing(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return compilation.MembersConstructing(RepoCompilation.SnippetTree(compilation), type => type.ToDisplayString() == "Target.Built");
    }
}
