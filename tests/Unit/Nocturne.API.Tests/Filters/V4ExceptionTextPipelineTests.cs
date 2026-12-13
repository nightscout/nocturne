using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Filters;

/// <summary>
/// Runs the statistics and setup answers through the real pipeline rather than a hand-built
/// context: a filter on a controller class has to be discovered as metadata, run for an async
/// action, and answer before <c>UseExceptionHandler</c> turns the exception into a 500.
/// </summary>
[Trait("Category", "Unit")]
public class V4ExceptionTextPipelineTests : IClassFixture<GoldenFileWebAppFactory>
{
    private const string Text = "Not enough data points to calculate daily ratios";

    private const string Ratios =
        "/api/v4/statistics/daily-basal-bolus-ratios?startDate=2026-01-01T00:00:00Z&endDate=2026-01-08T00:00:00Z";

    private readonly Mock<IStatisticsService> _statistics = new();
    private readonly Mock<ISetupHubService> _setupHub = new();
    private readonly Mock<IPredictionService> _predictions = new();
    private readonly HttpClient _client;

    public V4ExceptionTextPipelineTests(GoldenFileWebAppFactory factory)
    {
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings
            .Setup(r => r.GetTimezoneAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync("UTC");

        _client = factory
            .WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    services.AddScoped(_ => _statistics.Object);
                    services.AddScoped(_ => therapySettings.Object);
                    services.AddScoped(_ => _setupHub.Object);
                    services.AddScoped(_ => _predictions.Object);
                }))
            .CreateClient();
    }

    private void StatisticsThrow(Exception exception) =>
        _statistics
            .Setup(s => s.CalculateDailyBasalBolusRatios(
                It.IsAny<IEnumerable<Bolus>>(),
                It.IsAny<IEnumerable<Bolus>>(),
                It.IsAny<IEnumerable<TempBasal>>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<DateTime>(),
                It.IsAny<long>(),
                It.IsAny<TimeZoneInfo>(),
                It.IsAny<IEnumerable<BasalInjection>?>(),
                It.IsAny<IEnumerable<CarbIntake>?>()))
            .Throws(exception);

    [Theory]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(InvalidOperationException))]
    public async Task AFrameworkExceptionFromAStatisticsService_IsA5xxCarryingNoText(Type exception)
    {
        StatisticsThrow((Exception)Activator.CreateInstance(exception, Text)!);

        var response = await _client.GetAsync(Ratios);

        var body = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500, "the body was: {0}", body);
        body.Should().NotContain(Text);
    }

    [Theory]
    [InlineData(-1, 24, 30)]
    [InlineData(12, -1, 30)]
    [InlineData(12, 24, 0)]
    [InlineData(12, 24, -5)]
    public async Task ASiteChangeImpactWithAnUnusableWindow_Is400WithAFixedDetail(int before, int after, int bucket)
    {
        var response = await PostSiteChangeImpact(before, after, bucket);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the body was: {0}", body);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Status.Should().Be(400);
        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be("The hours must not be negative and the bucket size must be at least one minute.");
    }

    [Theory]
    [InlineData(0, 24, 30)]
    [InlineData(12, 0, 30)]
    [InlineData(12, 24, 1)]
    public async Task ASiteChangeImpactAtTheEdgeOfAUsableWindow_IsNotRefused(int before, int after, int bucket)
    {
        var response = await PostSiteChangeImpact(before, after, bucket);

        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    private Task<HttpResponseMessage> PostSiteChangeImpact(int before, int after, int bucket) =>
        _client.PostAsJsonAsync(
            "/api/v4/statistics/site-change-impact",
            new
            {
                entries = Array.Empty<object>(),
                deviceEvents = Array.Empty<object>(),
                hoursBeforeChange = before,
                hoursAfterChange = after,
                bucketSizeMinutes = bucket,
            });

    [Fact]
    public async Task ASetupRefusal_Is409WithTheServicesOwnText()
    {
        _setupHub
            .Setup(s => s.ConfirmAboutAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SetupConflictException("There is no patient record to confirm."));

        var response = await _client.PostAsync("/api/v4/setup-hub/items/about/confirm", null);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, "the body was: {0}", body);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Detail.Should().Be("There is no patient record to confirm.");
    }

    [Fact]
    public async Task ATenantThatIsNotFoundDuringSetup_IsADefectNotAConflict()
    {
        const string tenant = "Tenant 0192 not found";
        _setupHub
            .Setup(s => s.ConfirmAboutAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(tenant));

        var response = await _client.PostAsync("/api/v4/setup-hub/items/about/confirm", null);

        var body = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500, "the body was: {0}", body);
        body.Should().NotContain(tenant);
    }

    [Fact]
    public async Task APredictionSourceWithNoForecastToGive_Is404WithAFixedDetail()
    {
        _predictions
            .Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoForecastToGiveException("No glucose readings available for predictions"));

        var response = await _client.GetAsync("/api/v4/predictions");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.NotFound, "the body was: {0}", body);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Detail.Should().Be("The prediction source has no forecast to give.");
    }

    [Fact]
    public async Task ADefectInvalidOperationFromTheForecast_IsA5xxCarryingNoText()
    {
        const string defect = "The profile could not be read, so there is no forecast.";
        _predictions
            .Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(defect));

        var response = await _client.GetAsync("/api/v4/predictions");

        var body = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500, "the body was: {0}", body);
        body.Should().NotContain(defect);
    }
}
