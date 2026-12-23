using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Extensions;

/// <summary>
/// A number setting means the same on a machine whose culture writes a decimal comma, and the same in a
/// section as in an environment variable.
/// </summary>
[Trait("Category", "Unit")]
public class ConfiguredNumberTests
{
    [Theory]
    [InlineData("TimezoneOffset", "5.5")]
    [InlineData("TimezoneOffset", "5,5")]
    [InlineData("CONNECT_TEST_TIMEZONE_OFFSET", "5.5")]
    [InlineData("CONNECT_TEST_TIMEZONE_OFFSET", "5,5")]
    [InlineData("Connectors:Test:TimezoneOffset", "5.5")]
    [InlineData("Connectors:Test:TimezoneOffset", "5,5")]
    [InlineData("connectors:test:timezoneoffset", "5,5")]
    [InlineData("Parameters:Connectors:Test:TimezoneOffset", "5,5")]
    [InlineData("Connectors:Settings:TimezoneOffset", "5.5")]
    [InlineData("Connectors:Settings:TimezoneOffset", "5,5")]
    public void AnOffsetIsReadWithEitherSeparator(string key, string text)
    {
        var (config, refused) = Bound((key, text));

        config.TimezoneOffset.Should().Be(5.5);
        refused.Should().BeEmpty();
    }

    [Theory]
    [InlineData("TEST_RATIO", "5.5")]
    [InlineData("TEST_RATIO", "5,5")]
    [InlineData("Connectors:Test:Ratio", "5,5")]
    [InlineData("Connectors:Settings:Ratio", "5,5")]
    public void ANumberPropertyIsReadWithEitherSeparator(string key, string text) =>
        Bound((key, text)).Config.Ratio.Should().Be(5.5);

    [Fact]
    public void EveryFloatingPointTypeOfASectionIsReadWithEitherSeparator()
    {
        var (config, _) = Bound(
            ("Connectors:Test:Price", "5,5"),
            ("Connectors:Test:Factor", "6,5"),
            ("Connectors:Test:OptionalRatio", "7,5"));

        config.Price.Should().Be(5.5m);
        config.Factor.Should().Be(6.5f);
        config.OptionalRatio.Should().Be(7.5);
    }

    [Theory]
    [InlineData("TimezoneOffset", "1.234,5")]
    [InlineData("CONNECT_TEST_TIMEZONE_OFFSET", "1,234.5")]
    [InlineData("TEST_RATIO", "1,2,3")]
    [InlineData("TEST_RATIO", "ten")]
    [InlineData("Connectors:Test:TimezoneOffset", "ten")]
    [InlineData("Connectors:Test:TimezoneOffset", "1,2,3")]
    [InlineData("Connectors:Settings:TimezoneOffset", "ten")]
    [InlineData("Connectors:Settings:TimezoneOffset", "1,2,3")]
    [InlineData("Connectors:Test:Price", "1e99")]
    [InlineData("Connectors:Test:OptionalRatio", "ten")]
    [InlineData("Connectors:Test:BatchSize", "5.5")]
    [InlineData("CONNECT_TEST_BATCH_SIZE", "many")]
    [InlineData("CONNECT_TEST_ENABLED", "maybe")]
    [InlineData("Connectors:Test:GlucoseProcessing", "Rough")]
    [InlineData("Connectors:Test:GlucoseProcessing", "99")]
    [InlineData("Connectors:Settings:GlucoseProcessing", "99")]
    [InlineData("Connectors:Test:OptionalProcessing", "99")]
    [InlineData("Connectors:Test:Fixed", "ten")]
    public void ARefusedTextLeavesTheSettingAsItWasAndNamesItsKey(string key, string text)
    {
        var (config, refused) = Bound((key, text));

        config.Should().BeEquivalentTo(new TestConnectorConfiguration { TimezoneOffset = 3 });
        refused.Should().Equal(key);
    }

    /// <summary><c>Bind</c> knows only property names, so these reach the property through its declared key.</summary>
    [Fact]
    public void ASettingWhoseKeyIsNotItsPropertyNameIsReadAndRefusedAlike()
    {
        var (config, refused) = Bound(
            ("Connectors:Test:Username", "someone"), ("Connectors:Test:LookbackDays", "many"));

        config.TestUsername.Should().Be("someone");
        config.Days.Should().Be(10);
        refused.Should().Equal("Connectors:Test:LookbackDays");
        Bound(("Connectors:Test:LookbackDays", "20")).Config.Days.Should().Be(20);
        Bound(("CONNECT_TEST_USERNAME", "someone")).Config.TestUsername.Should().Be("someone");
    }

    [Fact]
    public void AnOptionInAnEnvironmentVariableIsReadByNameOrRefused()
    {
        var (read, refused) = Bound(("CONNECT_TEST_GLUCOSE_PROCESSING", "unsmoothed"));
        read.GlucoseProcessing.Should().Be(GlucoseProcessing.Unsmoothed);
        refused.Should().BeEmpty();

        var (kept, refusedOption) = Bound(("CONNECT_TEST_GLUCOSE_PROCESSING", "Rough"));
        kept.GlucoseProcessing.Should().Be(GlucoseProcessing.Smoothed);
        refusedOption.Should().Equal("CONNECT_TEST_GLUCOSE_PROCESSING");
    }

    [Fact]
    public void ARefusedTextOfTheConnectorLeavesTheSharedSetting()
    {
        var (config, _) = Bound(
            ("Connectors:Settings:TimezoneOffset", "5,5"), ("Connectors:Test:TimezoneOffset", "ten"));

        config.TimezoneOffset.Should().Be(5.5);
    }

    [Theory]
    [InlineData("Connectors:Test:TimezoneOffset")]
    [InlineData("Connectors:Test:BatchSize")]
    [InlineData("CONNECT_TEST_TIMEZONE_OFFSET")]
    public void AnEmptyTextIsNoSetting(string key)
    {
        var (config, refused) = Bound((key, ""));

        config.Should().BeEquivalentTo(new TestConnectorConfiguration { TimezoneOffset = 3 });
        refused.Should().BeEmpty();
    }

    /// <summary>Beside a number that has to be rewritten, and beside none, the binder reads the rest itself.</summary>
    [Theory]
    [InlineData("5,5")]
    [InlineData(null)]
    public void TheRestOfASectionIsBoundAsBefore(string? offset)
    {
        var (config, refused) = Bound(
            ("Connectors:Test:TimezoneOffset", offset),
            ("Connectors:Test:BatchSize", "0x10"),
            ("Connectors:Test:Enabled", "FALSE"),
            ("Connectors:Test:GlucoseProcessing", "unsmoothed"),
            ("Connectors:Test:OptionalProcessing", "unsmoothed"),
            ("Connectors:Test:OptionalCount", "4"),
            ("Connectors:Settings:OptionalRatio", "7,5"),
            ("Connectors:Test:OptionalRatio", ""),
            ("Connectors:Test:Note", "1,5"),
            ("Connectors:Test:Names:0", "a"),
            ("Connectors:Test:Names:1", "b"),
            ("Connectors:Test:Inner", "text"),
            ("Connectors:Test:Inner:Depth", "2"),
            ("Connectors:Test:NoSuchSetting", "ten"));

        config.BatchSize.Should().Be(16);
        config.Enabled.Should().BeFalse();
        config.GlucoseProcessing.Should().Be(GlucoseProcessing.Unsmoothed);
        config.OptionalProcessing.Should().Be(GlucoseProcessing.Unsmoothed);
        config.OptionalCount.Should().Be(4);
        config.OptionalRatio.Should().BeNull();
        config.Note.Should().Be("1,5");
        config.Names.Should().Equal("a", "b");
        config.Inner.Depth.Should().Be(2);
        refused.Should().BeEmpty();
    }

    /// <summary>What <c>Bind</c> alone makes of the same sections, beside a number and beside none.</summary>
    [Theory]
    [InlineData("""{ "Note": null }""")]
    [InlineData("""{ "note": null, "OPTIONALCOUNT": null }""")]
    [InlineData("""{ "Note": "" , "OptionalCount": "" }""")]
    [InlineData("""{ "Names": ["a", null, "", "b"], "Labels": ["y"] }""")]
    [InlineData("""{ "Names": [], "Labels": [], "Map": {} }""")]
    [InlineData("""{ "Names": null, "Labels": null, "Map": null }""")]
    [InlineData("""{ "Inner": { "Depth": 2, "Label": null } }""")]
    [InlineData("""{ "inner": { "depth": 2 }, "Map": { "a": "1", "b": null } }""")]
    [InlineData("""{ "Inner": null }""")]
    [InlineData("""{ "Inner": {} }""")]
    [InlineData("""{ "BatchSize": null }""")]
    [InlineData("""{ "GlucoseProcessing": "1" }""")]
    [InlineData("""{ "Since": "2026-01-02T03:04:05.678+00:00" }""")]
    public void ASectionIsBoundAsTheBinderBindsIt(string own)
    {
        const string shared = """{ "Note": "shared", "OptionalCount": 7, "Inner": { "Depth": 9, "Label": "shared" }, "Map": { "a": "0" } }""";

        foreach (var ratio in new[] { "", ", \"Ratio\": 5.5" })
        {
            var configuration = new ConfigurationBuilder()
                .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(
                    $$"""{ "Connectors": { "Settings": {{shared}}, "Test": {{own[..^1]}}{{ratio}} } } }""")))
                .Build();
            var expected = new TestConnectorConfiguration();
            configuration.GetSection("Connectors:Settings").Bind(expected);
            configuration.GetSection("Connectors:Test").Bind(expected);

            var config = new TestConnectorConfiguration();
            configuration.BindConnectorConfiguration(config, "Test").Should().BeEmpty();

            config.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        }
    }

    [Theory]
    [InlineData("Rough", "Connectors:Settings:GlucoseProcessing", "Connectors:Test:GlucoseProcessing")]
    [InlineData("", "Connectors:Settings:GlucoseProcessing")]
    [InlineData("Unsmoothed,99", "Connectors:Settings:GlucoseProcessing", "Connectors:Test:GlucoseProcessing")]
    public void AnOptionNumberThatIsNoOptionIsRefusedAndNothingAfterItThrows(string own, params string[] refusedKeys)
    {
        var (config, refused) = Bound(
            ("Connectors:Settings:GlucoseProcessing", "99"), ("Connectors:Test:GlucoseProcessing", own));

        config.GlucoseProcessing.Should().Be(new TestConnectorConfiguration().GlucoseProcessing);
        refused.Should().Equal(refusedKeys);
    }

    [Fact]
    public void ANullBesideANumberReplacesTheSharedSetting()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Settings:Note"] = "shared",
                ["Connectors:Settings:OptionalCount"] = "7",
                ["Connectors:Test:Note"] = null,
                ["Connectors:Test:OptionalCount"] = null,
                ["Connectors:Test:Ratio"] = "5,5",
            })
            .Build();
        var config = new TestConnectorConfiguration();

        configuration.BindConnectorConfiguration(config, "Test");

        config.Note.Should().BeNull();
        config.OptionalCount.Should().BeNull();
        config.Ratio.Should().Be(5.5);
    }

    [Fact]
    public void BindingLeavesNothingWaitingForAReloadOfTheApplicationsConfiguration()
    {
        var settings = Configuration(("Connectors:Settings:Ratio", "4,5"), ("Connectors:Test:Ratio", "5,5"));
        var application = new Mock<IConfigurationRoot>();
        application.Setup(root => root.Providers).Returns(((IConfigurationRoot)settings).Providers);
        application.Setup(root => root[It.IsAny<string>()]).Returns((string key) => settings[key]);
        application.Setup(root => root.GetSection(It.IsAny<string>()))
            .Returns((string key) => new ConfigurationSection(application.Object, key));
        var config = new TestConnectorConfiguration();

        application.Object.BindConnectorConfiguration(config, "Test");

        config.Ratio.Should().Be(5.5);
        application.Verify(root => root.GetReloadToken(), Times.Never);
    }

    [Fact]
    public void ASettingThatCannotBeReadBackIsPassedOverAsTheBinderDoes()
    {
        var (config, refused) = Bound(("Connectors:Test:WriteOnly", "ten"), ("Connectors:Test:Ratio", "5,5"));

        config.Ratio.Should().Be(5.5);
        refused.Should().BeEmpty();
    }

    [Theory]
    [InlineData("5,5")]
    [InlineData(null)]
    public void ANestedTextThatCannotBeReadIsNotInTheException(string? ratio)
    {
        var bind = () => Bound(("Connectors:Test:Ratio", ratio), ("Connectors:Test:Inner:Depth", "hunter2"));

        bind.Should().Throw<InvalidOperationException>()
            .Which.ToString().Should().Contain("Connectors:Test").And.NotContain("hunter2");
    }

    [Theory]
    [InlineData("maybe", "true", false)]
    [InlineData("off", null, false)]
    [InlineData("0", null, false)]
    [InlineData("", "false", false)]
    [InlineData("", null, null)]
    [InlineData("true", "false", true)]
    [InlineData("true", "no", true)]
    [InlineData(null, "no", false)]
    [InlineData(null, null, null)]
    public void AnEnabledThatIsNoFlagTurnsTheConnectorOff(string? own, string? shared, bool? expected)
    {
        (string, string?)[] settings = [("Connectors:Test:Enabled", own), ("Connectors:Settings:Enabled", shared)];

        Configuration(settings).ConnectorEnabled("Test").Should().Be(expected);
        Bound(settings).Config.Enabled.Should().Be(expected ?? true);
    }

    [Theory]
    [InlineData("Connectors:Test:Enabled")]
    [InlineData("Connectors:Settings:Enabled")]
    public void AnEnabledThatIsNoFlagIsNamed(string key) =>
        Bound((key, "off")).Refused.Should().Equal(key);

    [Fact]
    public void ASettingOfTheConnectorsOwnTypeIsReadWhateverTypeTheCallerHoldsItAs()
    {
        BaseConnectorConfiguration config = new TestConnectorConfiguration();

        Configuration(("CONNECT_TEST_USERNAME", "someone"), ("TEST_RATIO", "5,5"), ("Connectors:Test:LookbackDays", "20"))
            .BindConnectorConfiguration(config, "Test");

        config.Should().BeEquivalentTo(new TestConnectorConfiguration { TestUsername = "someone", Ratio = 5.5, Days = 20 });
    }

    [Fact]
    public async Task StartupWarnsOnceOfASettingNoConnectorCanReadAndNeverOfItsValue()
    {
        using var provider = new ListLoggerProvider();
        var configuration = Configuration(
            ("Connectors:Settings:TimezoneOffset", "hunter2"), ("CONNECT_OTHER_BATCH_SIZE", "hunter2"));
        var services = new ServiceCollection().AddLogging(logging => logging.AddProvider(provider));
        services.AddConnectorConfiguration<TestConnectorConfiguration>(configuration);
        services.AddConnectorConfiguration<OtherConnectorConfiguration>(configuration);

        await using var host = services.BuildServiceProvider();
        foreach (var service in host.GetServices<IHostedService>())
        {
            await service.StartAsync(CancellationToken.None);
            await service.StopAsync(CancellationToken.None);
        }

        provider.Logger.WarningEvents.Select(entry => entry.Properties["SettingKey"])
            .Should().Equal("Connectors:Settings:TimezoneOffset", "CONNECT_OTHER_BATCH_SIZE");
        provider.Logger.Text.Should().NotContain(text => text.Contains("hunter2"));
    }

    [Fact]
    public void AConnectorWhoseSettingsAllReadRegistersNoWarning()
    {
        var services = new ServiceCollection();

        services.AddConnectorConfiguration<TestConnectorConfiguration>(Configuration(("Connectors:Test:TimezoneOffset", "5,5")));

        services.Should().NotContain(service => service.ServiceType == typeof(IHostedService));
    }

    private static IConfiguration Configuration(params (string Key, string? Text)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Where(s => s.Text is not null).Select(s => KeyValuePair.Create(s.Key, s.Text)))
            .Build();

    private static (TestConnectorConfiguration Config, IReadOnlyCollection<string> Refused) Bound(params (string Key, string? Text)[] settings)
    {
        using var _ = new CultureScope("de-DE");
        var config = new TestConnectorConfiguration { TimezoneOffset = 3 };

        return (config, Configuration(settings).BindConnectorConfiguration(config, "Test"));
    }

    [ConnectorRegistration("Test", "number-test", "TEST", "Test", "number-test-connector", Manufacturer = null, Relay = false)]
    public sealed class TestConnectorConfiguration : BaseConnectorConfiguration
    {
        [EnvironmentVariable("TEST_RATIO")]
        public double Ratio { get; set; } = 2;

        [ConnectorProperty(ConnectorPropertyKey.Username)]
        public string TestUsername { get; set; } = "";

        [ConnectorProperty(ConnectorPropertyKey.LookbackDays)]
        public int Days { get; set; } = 10;

        public decimal Price { get; set; } = 2;

        public float Factor { get; set; } = 2;

        public double? OptionalRatio { get; set; }

        public int? OptionalCount { get; set; }

        public GlucoseProcessing? OptionalProcessing { get; set; }

        public string Note { get; set; } = "";

        public List<string> Names { get; set; } = [];

        public string[] Labels { get; set; } = ["x"];

        public Dictionary<string, string> Map { get; set; } = [];

        public Inner Inner { get; set; } = new();

        /// <summary>A type whose converter writes less than the binder reads.</summary>
        public DateTimeOffset? Since { get; set; }

        public int Fixed { get; } = 1;

        public int WriteOnly
        {
            set => _ = value;
        }
    }

    public sealed class Inner
    {
        public int Depth { get; set; }

        public string Label { get; set; } = "";
    }

    [ConnectorRegistration("Other", "number-other", "OTHER", "Other", "number-other-connector", Manufacturer = null, Relay = false)]
    public sealed class OtherConnectorConfiguration : BaseConnectorConfiguration;
}
