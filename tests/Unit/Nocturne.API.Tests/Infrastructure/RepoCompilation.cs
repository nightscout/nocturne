using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Compilations of the repository's sources, for the guards that need a semantic model: what a name
/// or an expression is, not what it is spelled as. Source generators do not run, so a member a
/// generator would add is unbound; a guard asserts that every node it depends on is bound.
/// <see cref="Under"/> compiles any source root once per test process, and <see cref="OfSnippet"/>
/// compiles the inline sources a guard pins its own behaviour with.
/// </summary>
internal static class RepoCompilation
{
    private const string ApiAssembly = "Nocturne.API";

    private const string TestAssembly = "Nocturne.API.Tests";

    private const string BaseImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private const string WebImplicitUsings = """
        global using System.Net.Http.Json;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Hosting;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.Configuration;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    private static readonly Regex ProjectSdk = new("""<Project\s+Sdk="(?<sdk>[^"]+)""", RegexOptions.Compiled);

    private static readonly Lazy<IReadOnlyDictionary<string, MetadataReference>> ReferenceSet =
        new(ReadReferences, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly ConcurrentDictionary<string, Lazy<CSharpCompilation>> Roots = new(StringComparer.Ordinal);

    /// <summary>The <c>src/API</c> sources, compiled once per test process.</summary>
    public static CSharpCompilation Api => Under("src/API");

    /// <summary>
    /// The sources under a repository-relative directory (<c>src/API</c>, <c>src/Core</c>, <c>tests</c>),
    /// compiled once per test process. The projects whose folders it holds are left out of the
    /// references, so their sources bind to themselves and not to the built assemblies, and the
    /// implicit usings their SDKs add are in. A directory inside one project compiles with that
    /// project's name. A type from a project outside the references is an error type, so a guard
    /// asserts that every node it depends on is bound.
    /// </summary>
    public static CSharpCompilation Under(string root) =>
        Roots.GetOrAdd(root, key => new Lazy<CSharpCompilation>(() => Compile(key), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    private static CSharpCompilation Of(string assemblyName, IEnumerable<SyntaxTree> trees, IReadOnlyCollection<string> own) =>
        CSharpCompilation.Create(
            assemblyName,
            trees,
            ReferenceSet.Value.Where(reference => reference.Key != TestAssembly && !own.Contains(reference.Key, StringComparer.OrdinalIgnoreCase)).Select(reference => reference.Value),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));

    /// <summary>
    /// A compilation of one inline <paramref name="source"/> beside a <paramref name="support"/> file
    /// that holds the usings and declarations the snippets of a guard share.
    /// </summary>
    public static CSharpCompilation OfSnippet(string source, string support = "") =>
        OfSnippets(("", support), ("", source));

    /// <summary>
    /// A compilation of inline sources, each parsed with its repository-relative path, for a guard
    /// whose rule depends on the file a node is in. The sources are the compilation's last trees, in order.
    /// </summary>
    public static CSharpCompilation OfSnippets(params (string Path, string Source)[] files) =>
        Of(
            TestAssembly,
            files.Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.Path))
                .Prepend(CSharpSyntaxTree.ParseText(BaseImplicitUsings + WebImplicitUsings)),
            [ApiAssembly]);

    /// <summary>
    /// A compilation of one inline <paramref name="source"/> that references the built API, so a guard
    /// over the API's own types is pinned against them and not against a stand-in that can drift.
    /// </summary>
    public static CSharpCompilation BesideTheApi(SourceFile source, string support = "") =>
        Of(TestAssembly, [CSharpSyntaxTree.ParseText(BaseImplicitUsings + WebImplicitUsings), CSharpSyntaxTree.ParseText(support), source.Tree], []);

    /// <summary>What <paramref name="find"/> finds in every source under <c>src</c>, the migrations included.</summary>
    public static MemberUses ScanSrc(Func<CSharpCompilation, SourceFile, MemberUses> find)
    {
        var src = Under("src");
        return MemberUses.Of(RepoSources.Src.AsParallel().AsOrdered().Select(source => find(src, source)));
    }

    /// <summary>The syntax tree of the one inline source of an <see cref="OfSnippet"/> compilation.</summary>
    public static SyntaxTree SnippetTree(CSharpCompilation snippet) => snippet.SyntaxTrees[^1];

    private static CSharpCompilation Compile(string root)
    {
        var projects = ProjectsOf(root);
        var usings = BaseImplicitUsings + (projects.Any(project => project.IsWeb) ? WebImplicitUsings : "");
        var trees = RepoSources.Under(root).Select(file => file.Tree).Append(CSharpSyntaxTree.ParseText(usings));
        var names = projects.Select(project => project.Name).ToList();

        return Of(names.FirstOrDefault() ?? Path.GetFileName(root), trees, names);
    }

    private sealed record Project(string Name, bool IsWeb);

    private static List<Project> ProjectsOf(string root)
    {
        var directory = Path.Combine(RepoTree.Root, root);
        var found = RepoTree.EnumerateFiles(directory, "*.csproj").OrderBy(path => path, StringComparer.Ordinal).ToList();

        for (var above = new DirectoryInfo(directory); found.Count == 0 && above is not null; above = above.Parent)
            found = [.. above.EnumerateFiles("*.csproj").Select(file => file.FullName)];

        return [.. found.Select(path => new Project(
            Path.GetFileNameWithoutExtension(path),
            ProjectSdk.Match(File.ReadAllText(path)).Groups["sdk"].Value.EndsWith(".Web", StringComparison.Ordinal)))];
    }

    private static Dictionary<string, MetadataReference> ReadReferences()
    {
        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var references = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in trusted.Concat(Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (references.ContainsKey(name) || !IsManaged(path))
                continue;

            references.Add(name, MetadataReference.CreateFromFile(path));
        }

        return references;
    }

    private static bool IsManaged(string path)
    {
        try
        {
            AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
