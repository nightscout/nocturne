using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The repository's C# sources, read once per test process for the guards that scan them. Build
/// output and package stores are never walked (<see cref="RepoTree.EnumerateFiles"/>), and the generated EF
/// migration designers and model snapshot are left out: they hold only model-builder calls and are
/// most of the lines under <c>src</c>. A guard with a rule for the model's column defaults
/// (<c>HistoryClampLiftPremiseTests</c>) reads the snapshot on its own.
/// </summary>
internal static class RepoSources
{
    private static readonly Lazy<IReadOnlyList<SourceFile>> SrcFiles =
        new(() => Read("src"), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<IReadOnlyList<SourceFile>> TestFiles =
        new(() => Read("tests"), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Every source under <c>src</c>, in path order.</summary>
    public static IReadOnlyList<SourceFile> Src => SrcFiles.Value;

    /// <summary>Every source under <c>tests</c>, in path order.</summary>
    public static IReadOnlyList<SourceFile> Tests => TestFiles.Value;

    /// <summary>The sources under a repository-relative directory such as <c>src/API</c>.</summary>
    /// <exception cref="DirectoryNotFoundException">The directory is not in the checkout, so a
    /// guard listing a renamed one fails rather than scanning nothing.</exception>
    public static IEnumerable<SourceFile> Under(string directory)
    {
        if (!Directory.Exists(Path.Combine(RepoTree.Root, directory)))
            throw new DirectoryNotFoundException($"{directory} is not under {RepoTree.Root}.");

        var prefix = directory.TrimEnd('/') + "/";
        var tree = prefix.StartsWith("src/", StringComparison.Ordinal) ? Src
            : prefix.StartsWith("tests/", StringComparison.Ordinal) ? Tests
            : throw new ArgumentException($"{directory} is under neither src nor tests.", nameof(directory));

        return tree.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static List<SourceFile> Read(string tree) =>
        RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, tree), "*.cs")
            .Select(path => (Absolute: path, Relative: Path.GetRelativePath(RepoTree.Root, path).Replace('\\', '/')))
            .Where(file => !IsGeneratedMigration(file.Relative))
            .AsParallel()
            .Select(file => new SourceFile(file.Relative, File.ReadAllText(file.Absolute)))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToList();

    private static bool IsGeneratedMigration(string path) =>
        path.EndsWith(".Designer.cs", StringComparison.Ordinal)
        || path.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal);
}

/// <summary>One source file: its repository-relative path with forward slashes, its text, and its syntax tree, parsed on first use.</summary>
internal sealed class SourceFile
{
    private readonly Lazy<SyntaxTree> _tree;

    public SourceFile(string path, string text)
    {
        Path = path;
        Text = text;
        _tree = new(() => CSharpSyntaxTree.ParseText(text, path: path), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private SourceFile(string path, SyntaxTree tree)
    {
        Path = path;
        Text = tree.ToString();
        _tree = new(tree);
    }

    /// <summary>A source over a tree that already belongs to a compilation, such as an inline snippet's.</summary>
    public static SourceFile Of(SyntaxTree tree, string path = "C.cs") => new(path, tree);

    public string Path { get; }

    public string Text { get; }

    public SyntaxTree Tree => _tree.Value;
}
