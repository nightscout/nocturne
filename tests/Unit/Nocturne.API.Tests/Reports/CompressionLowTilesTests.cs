using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Tests.Services.Profiles;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The compression low tile reads the tenant's detection setting: a read that fails fails the panel
/// instead of answering as if detection were on or off, and detection turned off hides the figure.
/// </summary>
[Trait("Category", "Unit")]
public class CompressionLowTilesTests
{
    private static readonly DateTimeOffset To = new(2026, 10, 29, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_settings_read_that_fails_fails_the_panel()
    {
        var settings = new Mock<IUISettingsService>();
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new StoreOutage());

        var run = () => new CompressionLowsDataset().RunAsync(
            new CompressionLowsParameters(), Request(settings.Object), CancellationToken.None);

        await run.Should().ThrowAsync<StoreOutage>();
    }

    [Fact]
    public async Task Detection_turned_off_hides_the_figure_and_says_why()
    {
        var configuration = new UISettingsConfiguration();
        configuration.DataQuality.CompressionLowDetection.Enabled = false;
        var settings = new Mock<IUISettingsService>();
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(configuration);

        var output = await new CompressionLowsDataset().RunAsync(
            new CompressionLowsParameters(), Request(settings.Object), CancellationToken.None);

        output.Rows.Should().ContainSingle().Which["compressionLowsPerDay"].Should().BeNull();
        output.Sentence.Should().Contain("turned off");
    }

    private static ReportDatasetRequest Request(IUISettingsService settings) =>
        new(new CompressionLowsParameters(), ReportPanelKind.StatTiles, To.AddDays(-14), To, false,
            new HashSet<string>(), new ServiceCollection().AddSingleton(settings).BuildServiceProvider(), new ReportReadLog(),
            Now: To, Zone: TimeZoneInfo.Utc);
}
