using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Middleware;

/// <summary>
/// Pins where the API is allowed to learn a caller's address from.
/// </summary>
/// <remarks>
/// <see cref="Nocturne.API.Extensions.NocturneForwardedHeadersExtensions"/> resolves it from the right of
/// <c>X-Forwarded-For</c>, where only a hop can write. Reading the raw header somewhere else takes
/// the leftmost entry instead — the one a caller supplies — and no amount of care at the resolving
/// site helps if a controller quietly prefers its own reading.
/// </remarks>
[Trait("Category", "Guard")]
public class ClientAddressSourceCoverageTests
{
    /// <summary>
    /// The members of the API that name the header: a string whose constant value is its name, however it is
    /// built, the typed <c>Headers.XForwardedFor</c>, or the framework's constant for it. One of another
    /// project's constants holding the name is not seen.
    /// </summary>
    private static readonly AllowlistFence HeaderNames = new(
        "an address read straight from the header is the entry a caller chose, which then reaches audit rows and rate-limit partitions",
        Array.Empty<string>(),
        (compilation, source) => source.Path.StartsWith("src/API/Nocturne.API/", StringComparison.Ordinal)
            ? MemberUses.Of([NamingTheHeader(compilation, source), compilation.MembersUsing(
                source,
                [nameof(IHeaderDictionary.XForwardedFor), nameof(ForwardedHeadersDefaults.XForwardedForHeaderName)],
                symbol => symbol.IsMemberOrImplementation(typeof(IHeaderDictionary), nameof(IHeaderDictionary.XForwardedFor))
                    || symbol.IsMember(typeof(ForwardedHeadersDefaults), nameof(ForwardedHeadersDefaults.XForwardedForHeaderName)))])
            : MemberUses.None);

    private const string Header = "X-Forwarded-For";

    private static MemberUses NamingTheHeader(CSharpCompilation compilation, SourceFile source)
    {
        if (!source.Text.Contains("Forwarded", StringComparison.OrdinalIgnoreCase))
            return MemberUses.None;

        var model = compilation.GetSemanticModel(source.Tree);
        return new(
            [.. source.Tree.GetRoot().DescendantNodes()
                .Where(node => node is LiteralExpressionSyntax or BinaryExpressionSyntax or InterpolatedStringExpressionSyntax)
                .Where(node => model.GetConstantValue(node).Value is string text && text.Equals(Header, StringComparison.OrdinalIgnoreCase))
                .Select(node => $"{source.Path}: {EnclosingMember.Of(node)}")
                .Distinct()],
            []);
    }

    [Fact]
    public void NothingReadsTheForwardedForHeaderItself() => HeaderNames.ShouldAdmitOnlyTheListed("take the address from HttpContext.GetClientAddress()");

    [Fact]
    public void TheScan_ReachesTheApiSources()
    {
        var files = SourceFiles();

        files.Should().HaveCountGreaterThan(200,
            "a scan that found nothing would pass while guarding nothing");
        files.Should().Contain(file => file.Path.EndsWith("/Program.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("class C { object M(HttpContext c) => c.Request.Headers[\"X-Forwarded-For\"]; }", true)]
    [InlineData("class C { object M(HttpContext c) => c.Request.Headers[\"x-forwarded-for\"].FirstOrDefault()?.Split(',')[0]!; }", true)]
    [InlineData("class C { bool M(HttpContext c) => c.Request.Headers.TryGetValue(\"X-Forwarded-For\", out _); }", true)]
    [InlineData("class C { object M(HttpContext c) => c.Request.Headers[\"X-Forwarded\" + \"-For\"]; }", true)]
    [InlineData("class C { object M(HttpContext c) => c.Request.Headers.XForwardedFor; }", true)]
    [InlineData("using Microsoft.AspNetCore.HttpOverrides;\nclass C { object M(HttpContext c) => c.Request.Headers[ForwardedHeadersDefaults.XForwardedForHeaderName]; }", true)]
    [InlineData("class C { /// <c>X-Forwarded-For</c>\n object M(HttpContext c) => c.Request.Headers.Host; }", false)]
    [InlineData("class C { string M() => \"how many X-Forwarded-For entries\"; }", false)]
    [InlineData("using Microsoft.AspNetCore.HttpOverrides;\nclass C { object M() => ForwardedHeaders.XForwardedFor; }", false)]
    public void TheDetector_RecognisesTheReadItForbids(string source, bool expected)
    {
        var found = HeaderNames.FoundIn(new SourceFile("src/API/Nocturne.API/X.cs", source));

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected ? ["src/API/Nocturne.API/X.cs: C.M"] : []);
    }

    private static List<SourceFile> SourceFiles() => [.. RepoSources.Under("src/API/Nocturne.API")];
}
