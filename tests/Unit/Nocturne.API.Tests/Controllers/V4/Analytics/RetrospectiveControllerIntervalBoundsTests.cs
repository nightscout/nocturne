using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// The interval of both timelines is refused out of range by MVC validation, with a 400 that names
/// the parameter. Each case goes through the real pipeline.
/// </summary>
public partial class RetrospectiveControllerTests
{
    [Theory]
    [InlineData("timeline", 0)]
    [InlineData("timeline", -1)]
    [InlineData("timeline", AnalyticsIntervalBounds.MaxMinutes + 1)]
    [InlineData("timeline", int.MaxValue)]
    [InlineData("basal-timeline", 0)]
    [InlineData("basal-timeline", -1)]
    [InlineData("basal-timeline", AnalyticsIntervalBounds.MaxMinutes + 1)]
    [InlineData("basal-timeline", int.MaxValue)]
    public async Task AnIntervalOutOfRange_IsRefusedNamingTheParameter(string action, int interval)
    {
        using var host = ControllerPipelineHost.For(CreateController());

        var response = await host.GetTestClient().GetAsync(
            $"/api/v4/retrospective/{action}?date=2024-01-15&intervalMinutes={interval}");

        await ProblemBody.AssertRefusedAsync(response, "intervalMinutes");
    }

    [Theory]
    [InlineData("timeline", AnalyticsIntervalBounds.MinMinutes)]
    [InlineData("timeline", AnalyticsIntervalBounds.MaxMinutes)]
    [InlineData("basal-timeline", AnalyticsIntervalBounds.MinMinutes)]
    [InlineData("basal-timeline", AnalyticsIntervalBounds.MaxMinutes)]
    public async Task AnIntervalAtItsBound_IsNotRefused(string action, int interval)
    {
        using var host = ControllerPipelineHost.For(CreateController());

        var response = await host.GetTestClient().GetAsync(
            $"/api/v4/retrospective/{action}?date=2024-01-15&intervalMinutes={interval}");

        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }
}
