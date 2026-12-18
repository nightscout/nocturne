using Microsoft.CodeAnalysis;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The legacy read cache is cleared by <c>LegacyReadCacheSubscriber</c> off the record-changed event,
/// so a writer that announces its write reaches every subscriber and not that one alone. A writer that
/// calls <c>ILegacyReadCacheInvalidation.WrittenAsync</c> itself is a second channel: a new caller is a
/// writer to move onto the publisher.
/// </summary>
/// <remarks>
/// A caller is a member with a name the model binds to <c>WrittenAsync</c> of the interface or of a
/// type that implements it, however the receiver's type is spelt. A <c>WrittenAsync</c> of another
/// type is not a caller.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class LegacyReadCacheWriterAllowlistTests
{
    private const string Method = "WrittenAsync";

    private const string Invalidation = "Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation";

    private static readonly string[] Allowed =
    [
        "src/API/Nocturne.API/Services/Caching/LegacyReadCacheSubscriber.cs: LegacyReadCacheSubscriber.OnChangedAsync",
    ];

    private static readonly MemberUses Callers = MemberUses.Of(
        RepoSources.Src.Select(source => RepoCompilation.Under("src").MembersUsing(source, [Method], IsWrittenAsync)));

    [Fact]
    public void OnlyTheAllowlistClearsTheLegacyReadCacheDirectly()
    {
        Callers.Unbound.Should().BeEmpty($"a {Method} the scan cannot bind may clear the legacy read cache");
        Callers.Members.Except(Allowed).Should().BeEmpty(
            $"{Method} clears the legacy read cache outside the record-changed event; publish the write instead");
    }

    [Fact]
    public void EveryAllowlistEntryStillCallsIt()
    {
        Allowed.Except(Callers.Members).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Theory]
    [InlineData("using I = Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation;\nclass C { Task M(I i) => i.WrittenAsync([]); }")]
    [InlineData("class C { Task M(Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation i) => i.WrittenAsync([]); }")]
    [InlineData("class C { Func<IReadOnlyCollection<Type>, Task> M(global::Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation i) => i.WrittenAsync; }")]
    [InlineData("class C { Task M(Impl i) => i.WrittenAsync([]); }")]
    [InlineData("class C { Task M(Impl i) => i?.WrittenAsync([]) ?? Task.CompletedTask; }")]
    public void The_guard_sees_a_call_however_the_type_is_spelt(string source) =>
        Scan(source).Members.Should().Equal(": C.M");

    [Fact]
    public void A_method_of_the_same_name_on_another_type_is_not_a_call()
    {
        var scan = Scan("class C { Task M(Other o) => o.WrittenAsync([]); }\nclass Other { public Task WrittenAsync(IReadOnlyCollection<Type> t) => Task.CompletedTask; }");

        scan.Unbound.Should().BeEmpty();
        scan.Members.Should().BeEmpty("the name match counted every WrittenAsync, whatever its type");
    }

    [Fact]
    public void A_call_the_scan_cannot_bind_is_reported() =>
        Scan("class C { Task M(Missing m) => m.WrittenAsync([]); }").Unbound.Should().ContainSingle();

    private const string Support = """
        class Impl : Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation
        {
            public Task WrittenAsync(IReadOnlyCollection<Type> models) => Task.CompletedTask;
        }
        """;

    private static MemberUses Scan(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return compilation.MembersUsing(RepoCompilation.SnippetTree(compilation), [Method], IsWrittenAsync);
    }

    private static bool IsWrittenAsync(ISymbol symbol) => symbol.IsMemberOrImplementation(Invalidation, Method);
}
