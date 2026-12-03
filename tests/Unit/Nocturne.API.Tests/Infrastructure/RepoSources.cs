using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The repository's C# sources, read once per test process for the guards that scan them. Build
/// output and package installs are left out, as are the generated EF migration designers and model snapshot: they hold
/// only model-builder calls and are most of the lines under <c>src</c>. A guard with a rule for
/// the model's column defaults (<c>HistoryClampLiftPremiseTests</c>) reads the snapshot on its own.
/// </summary>
internal static class RepoSources
{
    public static string Root { get; } = FindRoot();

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
        if (!Directory.Exists(Path.Combine(Root, directory)))
            throw new DirectoryNotFoundException($"{directory} is not under {Root}.");

        var prefix = directory.TrimEnd('/') + "/";
        var tree = prefix.StartsWith("src/", StringComparison.Ordinal) ? Src
            : prefix.StartsWith("tests/", StringComparison.Ordinal) ? Tests
            : throw new ArgumentException($"{directory} is under neither src nor tests.", nameof(directory));

        return tree.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static List<SourceFile> Read(string tree) =>
        Files(Path.Combine(Root, tree), "*.cs")
            .Select(path => (Absolute: path, Relative: Path.GetRelativePath(Root, path).Replace('\\', '/')))
            .Where(file => !IsGeneratedMigration(file.Relative))
            .ToList()
            .AsParallel()
            .Select(file => new SourceFile(file.Relative, File.ReadAllText(file.Absolute)))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The files matching <paramref name="pattern"/> under the absolute <paramref name="directory"/>, as absolute
    /// paths. The one recursive walk of the checkout every test uses: it never enters a link, build output
    /// (<c>bin</c>, <c>obj</c>), a package install (<c>node_modules</c>) or a dot directory. A pnpm install under
    /// <c>src/Web</c> (its <c>node_modules</c> and a local <c>.pnpm-store</c>) is a web of links that point at one
    /// another, which <see cref="SearchOption.AllDirectories"/> follows without end.
    /// </summary>
    public static IEnumerable<string> Files(string directory, string pattern)
    {
        foreach (var file in Directory.EnumerateFiles(directory, pattern, NoLinks))
            yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory, "*", NoLinks))
        {
            var name = Path.GetFileName(child);
            if (name.StartsWith('.') || SkippedDirectories.Contains(name))
                continue;
            foreach (var file in Files(child, pattern))
                yield return file;
        }
    }

    private static readonly EnumerationOptions NoLinks = new() { AttributesToSkip = FileAttributes.ReparsePoint };

    private static readonly HashSet<string> SkippedDirectories =
        new(["bin", "obj", "node_modules"], StringComparer.OrdinalIgnoreCase);

    private static bool IsGeneratedMigration(string path) =>
        path.EndsWith(".Designer.cs", StringComparison.Ordinal)
        || path.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "tests", "Unit")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"No tests/Unit directory above {AppContext.BaseDirectory}.");
    }
}

/// <summary>One source file: its repository-relative path with forward slashes, its text, and its syntax tree, parsed on first use.</summary>
internal sealed class SourceFile(string path, string text)
{
    private readonly Lazy<SyntaxTree> _tree =
        new(() => CSharpSyntaxTree.ParseText(text, path: path), LazyThreadSafetyMode.ExecutionAndPublication);

    public string Path { get; } = path;

    public string Text { get; } = text;

    public SyntaxTree Tree => _tree.Value;
}
