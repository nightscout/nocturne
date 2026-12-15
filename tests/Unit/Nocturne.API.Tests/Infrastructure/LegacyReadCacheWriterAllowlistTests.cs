using Microsoft.CodeAnalysis.CSharp;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The legacy read cache is cleared by <c>LegacyReadCacheSubscriber</c> off the record-changed event,
/// so a writer that announces its write reaches every subscriber and not that one alone. A writer that
/// calls <c>ILegacyReadCacheInvalidation.WrittenAsync</c> itself is a second channel: a new caller is a
/// writer to move onto the publisher.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class LegacyReadCacheWriterAllowlistTests
{
    private const string Contract = "Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation";

    private const string Method = "WrittenAsync";

    private static readonly string[] Allowed =
    [
        "src/API/Nocturne.API/Services/Caching/LegacyReadCacheSubscriber.cs: LegacyReadCacheSubscriber.OnChangedAsync",
    ];

    private static readonly (List<string> Callers, List<string> Unbound) Scanned = Scan();

    private static IReadOnlyList<string> Callers => Scanned.Callers;

    private static IReadOnlyList<string> Unbound => Scanned.Unbound;

    [Fact]
    public void OnlyTheAllowlistClearsTheLegacyReadCacheDirectly()
    {
        Callers.Except(Allowed).Should().BeEmpty(
            $"{Method} clears the legacy read cache outside the record-changed event; publish the write instead");
    }

    [Fact]
    public void EveryAllowlistEntryStillCallsIt()
    {
        Allowed.Except(Callers).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Fact]
    public void NoCallIsLeftUnbound()
    {
        Unbound.Should().BeEmpty("a call the scan cannot bind proves nothing about what it clears");
    }

    [Theory]
    [InlineData("class C { Task M(ILegacyReadCacheInvalidation i) => i.WrittenAsync([]); }", 1)]
    [InlineData("class C { Task? M(ILegacyReadCacheInvalidation? i) => i?.WrittenAsync([]); }", 1)]
    [InlineData("class C { Task M(Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation i) => i.WrittenAsync([]); }", 1)]
    [InlineData("using Cache = Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation;\nclass C { Task M(Cache i) => i.WrittenAsync([]); }", 1)]
    [InlineData("class C { Func<IReadOnlyCollection<Type>, Task> M(ILegacyReadCacheInvalidation i) => i.WrittenAsync; }", 1)]
    [InlineData("class C { Task M(Impl i) => i.WrittenAsync([]); }\nclass Impl : ILegacyReadCacheInvalidation { public Task WrittenAsync(IReadOnlyCollection<Type> models) => Task.CompletedTask; }", 1)]
    [InlineData("class C { Task M(Other o) => o.WrittenAsync(); }\nclass Other { public Task WrittenAsync() => Task.CompletedTask; }", 0)]
    public void TheGuardSeesACallHoweverItIsReached(string source, int expected)
    {
        var compilation = RepoCompilation.OfSnippet("using Nocturne.Core.Contracts.V4;\n" + source);
        var snippet = SourceFile.Of(RepoCompilation.SnippetTree(compilation));
        var reached = compilation.Reaching(snippet, Contract, Method);

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(expected);
    }

    private static (List<string> Callers, List<string> Unbound) Scan()
    {
        var compilation = RepoCompilation.Under("src");
        var reached = RepoSources.Src.Select(source => (source, Reached: compilation.Reaching(source, Contract, Method))).ToList();

        return (
            reached.SelectMany(r => r.Reached.Members(r.source)).Distinct().ToList(),
            reached.SelectMany(r => r.Reached.UnboundMembers(r.source)).ToList());
    }
}
