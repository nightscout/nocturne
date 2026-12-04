using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Connectors.Core.Tests;

/// <summary>
/// Locates the connector sources for tests that assert over source files rather than compiled output.
/// </summary>
internal static class RepositoryTree
{
    /// <summary>
    ///     The connector source files matching <paramref name="pattern"/>, without build output.
    /// </summary>
    public static List<string> ConnectorSources(string pattern = "*.cs") =>
        [.. RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, "src", "Connectors"), pattern)];
}
