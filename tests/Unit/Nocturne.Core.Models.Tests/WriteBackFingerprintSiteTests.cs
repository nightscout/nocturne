using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// A treatment's <c>location</c> and <c>arrow</c> count in its write-back fingerprint only when it carries
/// one, so the fingerprints stored rows keep of treatments without them still match.
/// </summary>
[Trait("Category", "Unit")]
public class WriteBackFingerprintSiteTests
{
    private static Treatment SiteChange(string? location = null, string? arrow = null) => new()
    {
        EventType = "Site Change",
        Mills = 1_788_249_600_000,
        Notes = "new pod",
        EnteredBy = "openaps://AAPS",
        Location = location,
        Arrow = arrow,
    };

    [Fact]
    public void A_device_event_with_no_site_keeps_its_fingerprint() =>
        WriteBackFingerprint.WithoutKeptFields(WriteBackFingerprint.Of(SiteChange())).Should().Be("2eb7bd0d4d93ef06120e1782af65deabbdd042d0d0d2269747b0b53c8e5cb0b5");

    [Theory]
    [InlineData("Front Left Lower Abdomen", null)]
    [InlineData(null, "Up")]
    [InlineData("Front Left Lower Abdomen", "Up")]
    public void A_site_changes_the_fingerprint(string? location, string? arrow) =>
        WriteBackFingerprint.Of(SiteChange(location, arrow)).Should().NotBe(WriteBackFingerprint.Of(SiteChange()));

    [Fact]
    public void A_location_and_an_arrow_count_apart() =>
        WriteBackFingerprint.Of(SiteChange("Up", null)).Should().NotBe(WriteBackFingerprint.Of(SiteChange(null, "Up")));

    [Fact]
    public void An_empty_site_reads_as_none_sent() =>
        WriteBackFingerprint.Of(SiteChange("", "")).Should().Be(WriteBackFingerprint.Of(SiteChange()));
}
