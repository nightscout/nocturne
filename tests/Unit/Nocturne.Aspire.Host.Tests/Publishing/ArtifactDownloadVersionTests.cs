using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// Every workflow and composite action downloads artifacts with <c>actions/download-artifact</c> v8 or
/// newer. Up to v5 a download whose connection stalled or dropped ended the step as a success with the
/// file cut off, and before v8 a file that differs from the uploaded digest only warned.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class ArtifactDownloadVersionTests
{
    private const int FirstThatFailsOnACutOffFile = 8;

    [GeneratedRegex(@"^[^#\r\n]*\buses:\s*[""']?actions/download-artifact@(?<ref>[^\s""'#]+)",
        RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex DownloadUse();

    [GeneratedRegex(@"^v(?<major>\d+)(\.\d+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionTag();

    [GeneratedRegex(@"\bdigest-mismatch\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex DigestOverride();

    internal static IEnumerable<string> Refs(string text) =>
        DownloadUse().Matches(text).Select(match => match.Groups["ref"].Value);

    internal static bool FailsOnACutOffFile(string reference) =>
        VersionTag().Match(reference) is { Success: true } tag
        && int.Parse(tag.Groups["major"].Value) >= FirstThatFailsOnACutOffFile;

    private static List<(string File, string Text)> Workflows() =>
        RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, ".github"), "*.y*ml")
            .Select(file => (Path.GetRelativePath(RepoTree.Root, file).Replace('\\', '/'), File.ReadAllText(file)))
            .ToList();

    [Fact]
    public void EveryDownloadFailsOnACutOffFile()
    {
        var uses = Workflows().SelectMany(w => Refs(w.Text).Select(reference => (w.File, Ref: reference))).ToList();

        uses.Should().Contain(use => use.File == ".github/actions/dotnet-build-output/action.yml");
        uses.Where(use => !FailsOnACutOffFile(use.Ref)).Select(use => $"{use.File} uses {use.Ref}")
            .Should().BeEmpty($"a download needs actions/download-artifact v{FirstThatFailsOnACutOffFile} or newer");
    }

    [Fact]
    public void NoDownloadAcceptsAnotherDigest() =>
        Workflows().Where(w => DigestOverride().IsMatch(w.Text)).Select(w => w.File)
            .Should().BeEmpty("digest-mismatch replaces the default, which fails the step");

    [Theory]
    [InlineData("      - uses: actions/download-artifact@v5", "v5")]
    [InlineData("        uses: \"actions/download-artifact@v8.0.1\"", "v8.0.1")]
    [InlineData("      # - uses: actions/download-artifact@v5", null)]
    [InlineData("      - uses: actions/upload-artifact@v6", null)]
    public void AUseIsReadWithItsRef(string line, string? reference) =>
        Refs($"steps:\n{line}\n").Should().Equal(reference is null ? [] : [reference]);

    [Fact]
    public void EveryUseOfAFileIsRead() =>
        Refs("- uses: actions/download-artifact@v5\n- uses: actions/download-artifact@v8\n").Should().Equal("v5", "v8");

    [Theory]
    [InlineData("v5", false)]
    [InlineData("v7.0.0", false)]
    [InlineData("main", false)]
    [InlineData("v8", true)]
    [InlineData("v10.1.0", true)]
    public void OnlyANewEnoughVersionPasses(string reference, bool passes) =>
        FailsOnACutOffFile(reference).Should().Be(passes);
}
