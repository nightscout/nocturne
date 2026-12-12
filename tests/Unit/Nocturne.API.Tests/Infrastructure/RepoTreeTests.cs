using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public sealed class RepoTreeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("repo-tree").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "class C;");
    }

    private IEnumerable<string> Found(string pattern) =>
        RepoTree.EnumerateFiles(_root, pattern)
            .Select(path => Path.GetRelativePath(_root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);

    [Fact]
    public void EnumerateFiles_DoesNotEnterAPackageStoreOrBuildOutput()
    {
        foreach (var relative in new[]
                 {
                     "a.cs", "node_modules/x.cs", ".pnpm-store/y.cs", "bin/z.cs", "obj/w.cs",
                     "nested/b.cs", "nested/node_modules/deep/c.cs", "nested/.pnpm-store/v3/d.cs", "nested/obj/Debug/e.cs", "nested/bin/f.cs",
                 })
            Write(relative);

        Found("*.cs").Should().Equal("a.cs", "nested/b.cs");
    }

    [Fact]
    public void EnumerateFiles_ReadsADirectoryWhoseNameOnlyContainsAPrunedName()
    {
        foreach (var relative in new[] { "objects/a.cs", "binary/b.cs", "my_node_modules/c.cs", "pnpm-store/d.cs", "obj.cs" })
            Write(relative);

        Found("*.cs").Should().Equal("binary/b.cs", "my_node_modules/c.cs", "obj.cs", "objects/a.cs", "pnpm-store/d.cs");
    }

    [Fact]
    public void EnumerateFiles_MatchesThePatternAgainstTheFileName()
    {
        foreach (var relative in new[] { "a.cs", "a.csproj", "sub/b.cs", "sub/+page.svelte", "sub/+page@.svelte", "sub/page.svelte" })
            Write(relative);

        Found("*.cs").Should().Equal("a.cs", "sub/b.cs");
        Found("+page*.svelte").Should().Equal("sub/+page.svelte", "sub/+page@.svelte");
        Found("*").Should().HaveCount(6);
    }
}
