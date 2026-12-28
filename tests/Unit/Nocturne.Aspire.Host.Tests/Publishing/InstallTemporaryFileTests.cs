using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>The installers run as root, and make each temporary file with <c>mktemp</c>.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class InstallTemporaryFileTests
{
    public static TheoryData<string> Scripts => new(
        Directory.EnumerateFiles(Path.Combine(RepoTree.Root, "src", "Aspire", "Nocturne.Aspire.Host", "install"), "*.sh")
            .Select(Path.GetFileName).OfType<string>());

    [Theory]
    [MemberData(nameof(Scripts))]
    public void NoScriptNamesAFileInTheSharedTemporaryDirectory(string script) =>
        File.ReadAllLines(Path.Combine(RepoTree.Root, "src", "Aspire", "Nocturne.Aspire.Host", "install", script))
            .Where(line => line.Contains("/tmp/", StringComparison.Ordinal))
            .Should().BeEmpty();
}
