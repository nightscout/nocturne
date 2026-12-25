using FluentAssertions;
using Nocturne.Connectors.Glooko.Configurations;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Configurations;

/// <summary>
/// Every allowed region resolves to its own API host and web origin, never to the US fallback.
/// </summary>
public class GlookoConstantsRegionTests
{
    [Theory]
    [InlineData("CA", "https://ca.api.glooko.com", "https://ca.my.glooko.com")]
    [InlineData("DE-FR", "https://de-fr.api.glooko.com", "https://de-fr.my.glooko.com")]
    [InlineData("de-fr", "https://de-fr.api.glooko.com", "https://de-fr.my.glooko.com")]
    [InlineData("EU", "https://eu.api.glooko.com", "https://eu.my.glooko.com")]
    [InlineData("US", "https://api.glooko.com", "https://my.glooko.com")]
    public void Region_resolves_to_its_own_host(string region, string baseUrl, string webOrigin)
    {
        GlookoConstants.ResolveBaseUrl(region).Should().Be(baseUrl);
        GlookoConstants.ResolveWebOrigin(region).Should().Be(webOrigin);
    }

    [Theory]
    [InlineData("https://ca.patient-api.glooko.com", "CA")]
    [InlineData("https://de-fr.patient-api.glooko.com", "DE-FR")]
    [InlineData("https://eu.patient-api.glooko.com", "EU")]
    [InlineData("https://us.patient-api.glooko.com", "US")]
    [InlineData("https://EU.Patient-Api.Glooko.com/", "EU")]
    [InlineData("https://eu.api.glooko.com", "EU")]
    [InlineData("https://api.glooko.com", "US")]
    [InlineData("https://patient-api.glooko.com", "US")]
    [InlineData("https://eu.patient-api.glooko.com.", "EU")]
    [InlineData("http://eu.patient-api.glooko.com", null)]
    [InlineData("https://jp.patient-api.glooko.com", null)]
    [InlineData("https://eu.my.glooko.com", null)]
    [InlineData("https://eu.patient-api.glooko.com.evil.example", null)]
    [InlineData("eu.patient-api.glooko.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Lookup_api_base_maps_to_its_region(string? apiBase, string? region)
    {
        GlookoConstants.RegionForApiBase(apiBase).Should().Be(region);
    }

    [Theory]
    [InlineData("Auto", true)]
    [InlineData(" auto ", true)]
    [InlineData("US", false)]
    [InlineData(null, false)]
    public void Auto_is_recognised_whatever_its_case(string? server, bool isAuto)
    {
        GlookoConstants.IsAutoRegion(server).Should().Be(isAuto);
    }

    [Fact]
    public void Every_allowed_region_has_both_mappings()
    {
        foreach (var region in GlookoConstants.AllowedRegions)
        {
            GlookoConstants.ServerMapping.Should().ContainKey(region);
            GlookoConstants.WebOriginMapping.Should().ContainKey(region);
        }
    }
}
