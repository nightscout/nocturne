using System.Text.RegularExpressions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Multitenancy;

/// <summary>
/// An origin built from the base domain comes from <c>BaseDomainOptions</c>, which holds the rules
/// for the apex, a site, a share and the year-in-review host. A string that interpolates a domain
/// after <c>https://</c> elsewhere builds one by hand and drifts from them. The guard reads
/// interpolated strings whose hole names a domain, so an origin built from a variable with another
/// name is outside it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class OriginsFromBaseDomainGuardTests
{
    private static readonly string[] Folders = ["src/API", "src/Infrastructure"];
    private const string Owner = "src/API/Nocturne.API/Multitenancy/MultitenancyConfiguration.cs";

    [GeneratedRegex(@"\$""https://[^""]*\{[^}""]*[Dd]omain[^}""]*\}")]
    private static partial Regex HandBuiltOrigin();

    [Theory]
    [InlineData("var o = $\"https://{baseDomain}\";")]
    [InlineData("var o = $\"https://{slug}.{options.BaseDomain}/x\";")]
    [InlineData("var o = $\"https://{token}.share.{_baseDomain}\";")]
    public void TheGuardSeesAnOriginBuiltFromTheBaseDomain(string line)
    {
        HandBuiltOrigin().IsMatch(line).Should().BeTrue();
    }

    [Theory]
    [InlineData("var o = $\"https://{host}/x\";")]
    [InlineData("var o = $\"{origin}/x\";")]
    public void TheGuardLeavesAnOriginItDoesNotTakeFromADomain(string line)
    {
        HandBuiltOrigin().IsMatch(line).Should().BeFalse();
    }

    [Fact]
    public void NoFileBuildsAnOriginFromTheBaseDomainByHand()
    {
        var root = RepoTree.Root;
        var offenders = Folders
            .SelectMany(folder => RepoTree.EnumerateFiles(Path.Combine(root, folder), "*.cs"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => path != Owner)
            .Where(path => HandBuiltOrigin().IsMatch(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        offenders.Should().BeEmpty("BaseDomainOptions.PublicOrigin, TenantOrigin, ShareOrigin and WrappedOrigin build origins");
    }
}
