using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Compatibility;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Abstractions;

namespace Nocturne.API.Tests.Services.Compatibility;

/// <summary>The maintenance run warns when the compatibility band is below Good, and only then.</summary>
[Trait("Category", "Unit")]
public class DiscrepancyMaintenanceServiceTests
{
    private static async Task<bool> WarnsAsync(double score, int totalRequests)
    {
        var read = new TaskCompletionSource();
        var repository = new Mock<IDiscrepancyAnalysisRepository>();
        repository
            .Setup(r => r.GetCompatibilityMetricsAsync(
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Callback(() => read.TrySetResult())
            .ReturnsAsync(new CompatibilityMetrics { TotalRequests = totalRequests, CompatibilityScore = score });
        var logger = new Mock<ILogger<DiscrepancyMaintenanceService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var services = new ServiceCollection().AddSingleton(repository.Object).BuildServiceProvider();
        var service = new DiscrepancyMaintenanceService(services, TimeProvider.System, logger.Object);

        await service.StartAsync(CancellationToken.None);
        await read.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        return logger.Invocations.Any(i => i.Method.Name == nameof(ILogger.Log) && Assert.IsType<LogLevel>(i.Arguments[0]) == LogLevel.Warning);
    }

    [Theory]
    [InlineData(84.9, true)]
    [InlineData(85.0, false)]
    [InlineData(100, false)]
    public async Task ABandBelowGood_WarnsWhenThereIsMeaningfulData(double score, bool warns)
    {
        (await WarnsAsync(score, totalRequests: 11)).Should().Be(warns);
    }

    [Fact]
    public async Task TooFewRequests_NeverWarn()
    {
        (await WarnsAsync(0, totalRequests: 10)).Should().BeFalse();
    }
}
