namespace Nocturne.API.Tests.Infrastructure;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class SymbolMatchingTests
{
    private const string Support = """
        global using Gadget = Shop.Widget;

        namespace Shop
        {
            public class Widget { public Widget() { } public Widget(int size) { } public static int Count => 0; public const int Max = 3; public static void Make() { } }
            public enum Colour { Red, Blue }
        }

        public static class Sink { public static object Take(Shop.Widget w) => w; }

        namespace Other
        {
            public class Widget { public static void Make() { } }
        }
        """;

    private static Reached Constructing(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return compilation.Constructing(SourceFile.Of(RepoCompilation.SnippetTree(compilation)), "Shop.Widget");
    }

    private static Reached Reaching(string source, string type, string member)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return compilation.Reaching(SourceFile.Of(RepoCompilation.SnippetTree(compilation)), type, member);
    }

    [Theory]
    [InlineData("class C { object M() => new Shop.Widget(); }", 1)]
    [InlineData("using Shop;\nclass C { object M() => new Widget(2); }", 1)]
    [InlineData("class C { object M() => new Gadget(); }", 1)]
    [InlineData("using Shop;\nclass C { Widget M() => new(); }", 1)]
    [InlineData("using Shop;\nclass C { Widget M() => new() { }; }", 1)]
    [InlineData("class C { object M() => new Other.Widget(); }", 0)]
    [InlineData("class C { object M() => Sink.Take(new()); }", 1)]
    [InlineData("using Shop;\nclass C { object M() => Widget.Count; }", 0)]
    [InlineData("using Shop;\nclass C { object M() => new Colour(); }", 0)]
    public void Constructing_sees_a_creation_however_the_type_is_spelt(string source, int expected)
    {
        var reached = Constructing(source);

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(expected);
    }

    [Fact]
    public void Constructing_reports_a_creation_of_a_type_it_cannot_bind()
    {
        Constructing("class C { object M() => new Widget(); }").Unbound.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("class C { void M() { Shop.Widget.Make(); } }", "Shop.Widget", "Make", 1)]
    [InlineData("class C { void M() { Gadget.Make(); } }", "Shop.Widget", "Make", 1)]
    [InlineData("using static Shop.Widget;\nclass C { void M() { Make(); } }", "Shop.Widget", "Make", 1)]
    [InlineData("using static Shop.Widget;\nclass C { int M() => Max; }", "Shop.Widget", "Max", 1)]
    [InlineData("using static Shop.Widget;\nclass C { int M() => Count; }", "Shop.Widget", "Count", 1)]
    [InlineData("class C { System.Action M() => Shop.Widget.Make; }", "Shop.Widget", "Make", 1)]
    [InlineData("using static Shop.Colour;\nclass C { object M() => Blue; }", "Shop.Colour", "Blue", 1)]
    [InlineData("class C { void M() { Other.Widget.Make(); } }", "Shop.Widget", "Make", 0)]
    [InlineData("class C { int Make() => 0; int M() => Make(); }", "Shop.Widget", "Make", 0)]
    public void Reaching_sees_a_member_however_the_type_is_spelt(string source, string type, string member, int expected)
    {
        var reached = Reaching(source, type, member);

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(expected);
    }

    [Fact]
    public void Reaching_reports_a_name_of_the_member_it_cannot_bind()
    {
        Reaching("class C { void M() { Missing.Make(); } }", "Shop.Widget", "Make").Unbound.Should().HaveCount(1);
    }

    [Fact]
    public void Reaching_reads_no_source_that_does_not_write_the_member()
    {
        Reaching("class C { void M() { Shop.Widget.Make(); } }", "Shop.Widget", "Count").Should().BeSameAs(Reached.None);
    }

    [Fact]
    public void Naming_counts_both_the_alias_and_the_name_it_stands_for()
    {
        var compilation = RepoCompilation.OfSnippet("using Mine = Shop.Widget;\nclass C { Mine? m; }", Support);
        var reached = compilation.Naming(SourceFile.Of(RepoCompilation.SnippetTree(compilation)), ["Shop.Widget"]);

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(2);
    }
}
