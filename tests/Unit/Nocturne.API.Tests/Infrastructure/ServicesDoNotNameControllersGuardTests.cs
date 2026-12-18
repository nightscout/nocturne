using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The host's services never name a controller namespace, so the dependency between them runs one
/// way: a controller calls a service, and a request or response type a service shares lives under
/// <c>Models</c>. A doc comment may still point a reader at the controller that calls a service.
/// </summary>
/// <remarks>
/// A name in code counts when the symbol it binds to sits in a <c>Nocturne</c> namespace with a
/// <c>Controllers</c> segment, however it reached the file: written in full, through a <c>using</c>,
/// an alias, a <c>using static</c> or a global using. A name that binds to nothing and reads as a
/// controller or its namespace counts too. A string literal, an interpolated string's text or a verbatim
/// string that holds <c>Nocturne.API.Controllers</c> counts, since a lookup by name reaches a controller
/// type without a bound name.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ServicesDoNotNameControllersGuardTests
{
    private const string Folder = "src/API/Nocturne.API/Services";

    private const string ControllersNamespace = "Nocturne.API.Controllers";

    private const string Support = """
        namespace Nocturne.API.Controllers { public class FooController { public static int Run() => 1; } public class FooRequest { } }
        namespace Nocturne.API.Models { public class FooResponse { } }
        """;

    [Fact]
    public void NoServiceFileNamesAControllerNamespace()
    {
        var compilation = RepoCompilation.Api;
        var namers = RepoSources.Under(Folder)
            .Select(file => (file.Path, Names: Controllers(compilation, file.Tree)))
            .Where(scan => scan.Names.Count > 0)
            .Select(scan => $"{scan.Path}: {string.Join(", ", scan.Names)}")
            .ToList();

        namers.Should().BeEmpty("a service reaches a controller's types through Models, never through its namespace");
    }

    [Theory]
    [InlineData("class C { Nocturne.API.Controllers.FooRequest R; }")]
    [InlineData("using Nocturne.API.Controllers;\nclass C { FooRequest R; }")]
    [InlineData("using Alias = Nocturne.API.Controllers.FooRequest;\nclass C { Alias R; }")]
    [InlineData("using static Nocturne.API.Controllers.FooController;\nclass C { int M() => Run(); }")]
    [InlineData("using Nocturne.API.Controllers;\nclass C { int M() => FooController.Run(); }")]
    public void The_guard_sees_a_controller_namespace_however_it_is_reached(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);

        Controllers(compilation, RepoCompilation.SnippetTree(compilation)).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("class C { object M() => System.Type.GetType(\"Nocturne.API.Controllers.FooController\"); }")]
    [InlineData("class C { object M(string n) => System.Type.GetType($\"Nocturne.API.Controllers.{n}\"); }")]
    [InlineData("class C { object M() => System.Type.GetType(@\"Nocturne.API.Controllers.FooController\"); }")]
    [InlineData("class C { string S = \"\"\"Nocturne.API.Controllers.FooController\"\"\"; }")]
    public void The_guard_sees_a_controller_type_named_in_a_string(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);

        Controllers(compilation, RepoCompilation.SnippetTree(compilation)).Should().NotBeEmpty();
    }

    [Fact]
    public void The_guard_sees_a_controller_type_a_global_using_brings_in()
    {
        var compilation = RepoCompilation.OfSnippet("class C { FooRequest R; }", "global using Nocturne.API.Controllers;\n" + Support);

        Controllers(compilation, RepoCompilation.SnippetTree(compilation)).Should().Equal("FooRequest");
    }

    [Theory]
    [InlineData("/// <see cref=\"Nocturne.API.Controllers.FooController\"/>\nclass C { }")]
    [InlineData("// Nocturne.API.Controllers.FooController\nclass C { string S = \"Controllers.\"; }")]
    [InlineData("class C { string S = \"Nocturne.API.Models.FooResponse\"; }")]
    [InlineData("using Nocturne.API.Models;\nclass C { FooResponse R; }")]
    [InlineData("class Controllers { public static int X; } class C { int M() => Controllers.X; }")]
    public void The_guard_passes_a_source_that_names_no_controller_namespace(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);

        Controllers(compilation, RepoCompilation.SnippetTree(compilation)).Should().BeEmpty();
    }

    [Fact]
    public void The_guard_counts_a_controller_name_it_cannot_bind()
    {
        var compilation = RepoCompilation.OfSnippet("class C { MissingController R; }");

        Controllers(compilation, RepoCompilation.SnippetTree(compilation)).Should().Equal("MissingController");
    }

    private static List<string> Controllers(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var names = new List<string>();

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
        {
            var symbol = model.BoundLoosely(name);
            var hit = symbol is null
                ? name.Identifier.ValueText.EndsWith("Controller", StringComparison.Ordinal) || name.Identifier.ValueText == "Controllers"
                : InControllers(symbol);

            if (hit)
                names.Add(name.Identifier.ValueText);
        }

        var strings = tree.GetRoot().DescendantTokens().Where(token =>
            (token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringTextToken
                or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
                or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.Utf8SingleLineRawStringLiteralToken
                or SyntaxKind.Utf8MultiLineRawStringLiteralToken)
            && token.ValueText.Contains(ControllersNamespace, StringComparison.Ordinal));
        names.AddRange(strings.Select(token => token.ValueText));

        return names;
    }

    private static bool InControllers(ISymbol symbol)
    {
        var space = symbol as INamespaceSymbol ?? symbol.ContainingNamespace;
        var path = space?.ToDisplayString().Split('.') ?? [];

        return path is ["Nocturne", ..] && path.Contains("Controllers");
    }
}
