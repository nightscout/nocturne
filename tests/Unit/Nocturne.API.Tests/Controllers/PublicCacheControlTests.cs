using System.Text.RegularExpressions;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// A hand-set <c>Cache-Control: public</c> lets the edge and <c>UseResponseCaching</c> serve one caller's response
/// to another, so it is allowed only where every caller gets the same bytes. <see cref="ResponseCachePolicyTests"/>
/// covers <c>[ResponseCache]</c>; this covers the header written by hand.
/// </summary>
/// <remarks>
/// A text match on purpose: the offence is the directive in a string, which binds to no symbol, and a value reaches
/// the header through a constant, a helper's parameter or a format, so the scan takes any literal that begins with it
/// in the file rather than following the writes it could bind. It does not see a bare <c>"public"</c> written
/// through the header indexer, nor a typed <c>CacheControlHeaderValue</c> with <c>Public</c> set; no source writes either.
/// </remarks>
[Trait("Category", "Unit")]
public partial class PublicCacheControlTests
{
    private static readonly string[] Allowed =
    [
        // An avatar by its content hash: the same bytes for everyone who holds the URL.
        "src/API/Nocturne.API/Controllers/V4/Account/AvatarController.cs",
        // A public year-in-review image by its link token, on a host that carries no tenant or caller.
        "src/API/Nocturne.API/Controllers/V4/Wrapped/WrappedPublicController.cs",
    ];

    [GeneratedRegex("\"public\\s*,|CacheControl\\s*=\\s*\"public\"", RegexOptions.IgnoreCase)]
    private static partial Regex PublicCacheControl();

    [Fact]
    [Trait("Category", "Guard")]
    public void OnlyTheAllowlistSetsAPublicCacheControl()
    {
        var setters = RepoSources.Under("src")
            .Where(f => f.Path.EndsWith(".cs", StringComparison.Ordinal) && PublicCacheControl().IsMatch(f.Text))
            .Select(f => f.Path)
            .ToList();

        setters.Should().BeEquivalentTo(Allowed, "a new public Cache-Control is added here deliberately or not at all");
    }

    [Fact]
    public void ThePatternSeesBothShapes()
    {
        PublicCacheControl().IsMatch("Response.Headers.CacheControl = \"public, max-age=600\";").Should().BeTrue();
        PublicCacheControl().IsMatch("const string X = \"public,max-age=60\";").Should().BeTrue();
        PublicCacheControl().IsMatch("Response.Headers.CacheControl = \"public\";").Should().BeTrue();
        PublicCacheControl().IsMatch("await AssignRoleAsync(subjectId, \"public\");").Should().BeFalse();
        PublicCacheControl().IsMatch("if (cacheControl.Contains(\"public\", StringComparison.OrdinalIgnoreCase))").Should().BeFalse();
    }
}
