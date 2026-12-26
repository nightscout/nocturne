using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Platform.Releases;
using Nocturne.API.Services.Telemetry;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Telemetry;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Telemetry;

[Trait("Category", "Unit")]
public class UsageReportTests
{
    [Theory]
    [InlineData("Production", true, false, true)]
    [InlineData("Development", true, false, false)]
    [InlineData("Testing", true, false, false)]
    [InlineData("Staging", true, false, false)]
    [InlineData("Production", false, false, false)]
    [InlineData("Production", true, true, false)]
    public void Only_a_release_in_production_without_demo_mode_sends(string environment, bool release, bool demo, bool sends)
    {
        var host = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == environment);
        var demoMode = Mock.Of<IDemoModeService>(d => d.IsEnabled == demo);

        UsageReportReceiver.For(host, new RunningRelease("0.5.0", release), demoMode).Address
            .Should().Be(sends ? new Uri("https://reports.nocturne.run/v1/reports") : null);
    }

    [Theory]
    [InlineData("docker", null, "docker")]
    [InlineData("docker", "podman", "podman")]
    [InlineData("helm", null, "helm")]
    [InlineData("home-assistant", null, "home-assistant")]
    [InlineData("proxmox", null, "proxmox")]
    [InlineData("Jane's server", null, "other")]
    [InlineData("", "podman", "other")]
    [InlineData(null, null, "other")]
    public void The_install_type_is_one_of_the_names_of_the_contract(string? setting, string? container, string expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NOCTURNE_INSTALL_TYPE"] = setting,
                ["container"] = container,
            })
            .Build();

        InstallType.Of(configuration).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, "xDrip-DexcomG6 on Jane's phone", "xdrip")]
    [InlineData("aaps", "Jane's phone", "aaps")]
    [InlineData(null, "openaps://Pixel 9", "openaps")]
    [InlineData(null, "openaps://known-aaps-phone", "aaps")]
    [InlineData("nightscout-connector", "xDrip-DexcomG6", null)]
    [InlineData("mongodb-import", "xDrip-DexcomG6", null)]
    [InlineData("janes-script", "Jane's phone", null)]
    [InlineData("manual", null, null)]
    [InlineData(null, null, null)]
    public void An_uploader_is_a_known_app_that_writes_here_itself(string? dataSource, string? device, string? expected)
    {
        var bucket = new WriterBucket("Glucose", null, dataSource, device, 1, 1, DateTime.UnixEpoch, DateTime.UnixEpoch);

        UsageReportComposer.UploaderOf(bucket, new HashSet<string> { "openaps://known-aaps-phone" }).Should().Be(expected);
    }

    [Fact]
    public void No_uploader_name_is_a_connectors()
    {
        UsageReportComposer.KnownUploaders.Should().Contain([DataSources.AndroidAps, DataSources.XDrip, DataSources.OpenAps]);
        UsageReportComposer.KnownUploaders.Should().NotContain(name => ConnectorMetadataService.GetByDataSourceId(name) != null);
    }

    [Fact]
    public void A_report_holds_whole_days_from_the_oldest_and_stays_within_the_limit()
    {
        var report = new UsageReport { Id = Guid.Empty, Version = "0.5.0", ActiveTenants = 1 };
        var day = new DateOnly(2026, 12, 1);
        var counts = Enumerable.Range(0, 31)
            .SelectMany(d => PageRouteIds.All.Select(p => new PageViewCount(day.AddDays(d), p, long.MaxValue)))
            .Reverse()
            .ToList();

        var (filled, through) = report.WithPageViews(counts);

        Encoding.UTF8.GetByteCount(filled.ToJson()).Should().BeLessThanOrEqualTo(256 * 1024);
        through.Should().NotBeNull().And.BeBefore(day.AddDays(30)).And.BeAfter(day);
        filled.PageViews!.Should().HaveCount((through!.Value.DayNumber - day.DayNumber + 1) * PageRouteIds.All.Count);
        filled.PageViews![0].Date.Should().Be(day);
    }

    [Theory]
    [InlineData(12, 0, 13 * 3600, "2026-12-26T13:00:00Z")]
    [InlineData(12, 1, 13 * 3600, "2026-12-27T13:00:00Z")]
    [InlineData(23, 30, 1800, "2026-12-27T00:30:00Z")]
    [InlineData(23, 30, 1799, "2026-12-28T00:29:59Z")]
    public void The_first_report_goes_out_at_the_drawn_time_at_least_an_hour_later(int hour, int minute, int second, string due)
    {
        var now = new DateTimeOffset(2026, 12, 26, hour, minute, 0, TimeSpan.Zero);

        UsageReportJob.FirstDue(new UsageReportStateEntity { SendSecond = second }, now)
            .Should().Be(DateTimeOffset.Parse(due, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task The_bots_are_not_handed_the_switch_as_a_platform()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        await new UsageReportStore(db.ContextFactory.AsNocturneFactory(), TimeProvider.System).SetTrackingAsync(false, default);
        var encryption = new Mock<ISecretEncryptionService>();
        encryption.SetupGet(e => e.IsConfigured).Returns(true);
        encryption.Setup(e => e.DecryptSecrets(It.IsAny<Dictionary<string, string>>())).Returns([]);
        var settings = new PlatformSettingsService(
            db.ContextFactory.AsNocturneFactory(), encryption.Object, Options.Create(new BaseDomainOptions()));

        (await settings.GetAllDecryptedAsync()).Should().BeEmpty();
        (await settings.GetAllAsync()).Select(s => s.Category).Should().NotContain(UsageReportStore.Category);
    }
}
