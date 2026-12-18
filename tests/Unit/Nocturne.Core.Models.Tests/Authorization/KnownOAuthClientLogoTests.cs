using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

/// <summary>The directory's logos exist in the folder the app serves them from.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class KnownOAuthClientLogoTests
{
    private static readonly string Logos = Path.Combine(
        RepoTree.Root, "src", "Web", "packages", "app", "static", "logos");

    public static TheoryData<string> LogoPaths() =>
        new(KnownOAuthClients.Entries.Where(e => e.LogoUri is not null).Select(e => e.LogoUri!));

    [Fact]
    public void The_logos_folder_is_read_from_the_repository()
    {
        Directory.Exists(Logos).Should().BeTrue();
        Directory.EnumerateFiles(Logos).Should().NotBeEmpty();
    }

    [Theory]
    [MemberData(nameof(LogoPaths))]
    public void A_logo_the_directory_names_is_a_file_the_app_serves(string logoUri)
    {
        logoUri.Should().StartWith("/logos/");
        File.Exists(Path.Combine(Logos, logoUri["/logos/".Length..])).Should().BeTrue();
    }
}
