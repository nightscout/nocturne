using System.IO.Enumeration;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// The repository checkout the tests run from: its root, and a walk of it that never enters build output or a
/// package store. A test that scans source files reads the tree through this and not through its own lookup.
/// </summary>
public static class RepoTree
{
    /// <summary>The checkout's root, found by walking up from the test binaries to the directory holding <c>tests/Unit</c>.</summary>
    public static string Root { get; } = RootAbove(AppContext.BaseDirectory);

    private static readonly HashSet<string> PrunedDirectories =
        new(["node_modules", ".pnpm-store", "bin", "obj"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The files under <paramref name="directory"/> matching <paramref name="pattern"/>, at any depth, without
    /// entering a directory named <c>node_modules</c>, <c>.pnpm-store</c>, <c>bin</c> or <c>obj</c>: a package
    /// store holds more files than the repository, so filtering its paths after a full walk is the cost this avoids.
    /// </summary>
    public static IEnumerable<string> EnumerateFiles(string directory, string pattern = "*") =>
        new FileSystemEnumerable<string>(
            directory,
            (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory && FileSystemName.MatchesSimpleExpression(pattern, entry.FileName),
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !PrunedDirectories.Contains(entry.FileName.ToString()),
        };

    /// <summary>The root of the checkout that holds <paramref name="start"/>: the nearest directory above it holding <c>tests/Unit</c>.</summary>
    public static string RootAbove(string start)
    {
        var directory = new DirectoryInfo(start);

        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "tests", "Unit")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"No tests/Unit directory above {start}.");
    }
}
