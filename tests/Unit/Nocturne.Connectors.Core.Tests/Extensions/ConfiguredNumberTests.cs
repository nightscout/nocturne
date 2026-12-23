using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Extensions;

/// <summary>A number setting means the same on a machine whose culture writes a decimal comma.</summary>
[Trait("Category", "Unit")]
public class ConfiguredNumberTests
{
    [Theory]
    [InlineData("TimezoneOffset", "5.5")]
    [InlineData("TimezoneOffset", "5,5")]
    [InlineData("CONNECT_TEST_TIMEZONE_OFFSET", "5.5")]
    [InlineData("CONNECT_TEST_TIMEZONE_OFFSET", "5,5")]
    public void AnOffsetIsReadWithEitherSeparator(string key, string text) =>
        Bound(key, text).TimezoneOffset.Should().Be(5.5);

    [Theory]
    [InlineData("5.5")]
    [InlineData("5,5")]
    public void ANumberPropertyIsReadWithEitherSeparator(string text) =>
        Bound("TEST_RATIO", text).Ratio.Should().Be(5.5);

    [Theory]
    [InlineData("TimezoneOffset", "1.234,5")]
    [InlineData("CONNECT_TEST_TIMEZONE_OFFSET", "1,234.5")]
    [InlineData("TEST_RATIO", "1,2,3")]
    [InlineData("TEST_RATIO", "ten")]
    public void ARefusedTextLeavesTheSettingAsItWas(string key, string text)
    {
        var config = Bound(key, text);

        config.TimezoneOffset.Should().Be(3);
        config.Ratio.Should().Be(2);
    }

    private static TestConnectorConfiguration Bound(string key, string text)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(key, text)])
            .Build();
        var config = new TestConnectorConfiguration { TimezoneOffset = 3 };

        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            configuration.BindConnectorConfiguration(config, "Test");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        return config;
    }

    private sealed class TestConnectorConfiguration : BaseConnectorConfiguration
    {
        [EnvironmentVariable("TEST_RATIO")]
        public double Ratio { get; set; } = 2;
    }
}
