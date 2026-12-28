using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Moq;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// The integers that size a statistics computation are refused out of range by MVC validation, with
/// a 400 that names the field, before the service runs. Each case goes through the real pipeline.
/// </summary>
public partial class StatisticsControllerTests
{
    private const string SiteChangeRoute = "/api/v4/statistics/site-change-impact";
    private const string SufficiencyRoute = "/api/v4/statistics/data-sufficiency";

    public static TheoryData<string, string, object?, string> RefusedBodyIntegers()
    {
        var data = new TheoryData<string, string, object?, string>();
        foreach (var (route, field, min, max) in new[]
        {
            (SiteChangeRoute, "HoursBeforeChange", SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours),
            (SiteChangeRoute, "HoursAfterChange", SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours),
            (SiteChangeRoute, "BucketSizeMinutes", SiteChangeImpactRequest.MinBucketSizeMinutes, SiteChangeImpactRequest.MaxBucketSizeMinutes),
            (SufficiencyRoute, "Days", DataSufficiencyRequest.MinDays, DataSufficiencyRequest.MaxDays),
            (SufficiencyRoute, "ExpectedReadingsPerDay", DataSufficiencyRequest.MinExpectedReadingsPerDay, DataSufficiencyRequest.MaxExpectedReadingsPerDay),
        })
        {
            foreach (var value in new[] { 0, -1, min - 1, max + 1, int.MaxValue })
                data.Add(route, field, value, field);
        }
        return data;
    }

    public static TheoryData<string, string, int> AcceptedBodyIntegers()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var (route, field, min, max) in new[]
        {
            (SiteChangeRoute, "HoursBeforeChange", SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours),
            (SiteChangeRoute, "HoursAfterChange", SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours),
            (SiteChangeRoute, "BucketSizeMinutes", SiteChangeImpactRequest.MinBucketSizeMinutes, SiteChangeImpactRequest.MaxBucketSizeMinutes),
            (SufficiencyRoute, "Days", DataSufficiencyRequest.MinDays, DataSufficiencyRequest.MaxDays),
            (SufficiencyRoute, "ExpectedReadingsPerDay", DataSufficiencyRequest.MinExpectedReadingsPerDay, DataSufficiencyRequest.MaxExpectedReadingsPerDay),
        })
        {
            data.Add(route, field, min);
            data.Add(route, field, max);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedBodyIntegers))]
    public async Task AStatisticsRequestIntegerOutOfRange_IsRefusedNamingTheField_BeforeTheServiceRuns(
        string route, string field, object? value, string expectedField)
    {
        var service = new Mock<IStatisticsService>(MockBehavior.Strict);
        using var host = ControllerPipelineHost.For(CreateController(statisticsService: service.Object));

        var response = await host.GetTestClient().PostAsJsonAsync(route, new Dictionary<string, object?> { [field] = value });

        await ProblemBody.AssertRefusedAsync(response, expectedField);
        service.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(AcceptedBodyIntegers))]
    public async Task AStatisticsRequestIntegerAtItsBound_IsAccepted(string route, string field, int value)
    {
        using var host = ControllerPipelineHost.For(
            CreateController(statisticsService: new StatisticsService(TimeProvider.System)));

        var response = await host.GetTestClient().PostAsJsonAsync(route, new Dictionary<string, object?> { [field] = value });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static string SiteChangeQuery(string field, int value) =>
        $"{SiteChangeRoute}?startDate=2026-03-01T00:00:00Z&endDate=2026-03-08T00:00:00Z&{field}={value}";

    public static TheoryData<string, int, bool> SiteChangeQueryIntegers()
    {
        var data = new TheoryData<string, int, bool>();
        foreach (var (field, min, max) in new[]
        {
            ("hoursBeforeChange", SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours),
            ("hoursAfterChange", SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours),
            ("bucketSizeMinutes", SiteChangeImpactRequest.MinBucketSizeMinutes, SiteChangeImpactRequest.MaxBucketSizeMinutes),
        })
        {
            data.Add(field, 0, false);
            data.Add(field, min - 1, false);
            data.Add(field, max + 1, false);
            data.Add(field, min, true);
            data.Add(field, max, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SiteChangeQueryIntegers))]
    public async Task ASiteChangeQueryInteger_IsAcceptedAtItsBound_AndRefusedPastIt(string field, int value, bool accepted)
    {
        using var host = ControllerPipelineHost.For(
            CreateController(statisticsService: new StatisticsService(TimeProvider.System)));

        var response = await host.GetTestClient().GetAsync(SiteChangeQuery(field, value));

        if (accepted)
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        else
            await ProblemBody.AssertRefusedAsync(response, field);
    }

    [Theory]
    [InlineData(SiteChangeRoute)]
    [InlineData(SufficiencyRoute)]
    public async Task AStatisticsRequestWithNoIntegers_KeepsItsDefaults(string route)
    {
        using var host = ControllerPipelineHost.For(
            CreateController(statisticsService: new StatisticsService(TimeProvider.System)));

        var response = await host.GetTestClient().PostAsJsonAsync(route, new { });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public void TheDefaultsOfTheBoundedStatisticsRequests_AreUnchanged()
    {
        var siteChange = new SiteChangeImpactRequest();
        var sufficiency = new DataSufficiencyRequest();

        (siteChange.HoursBeforeChange, siteChange.HoursAfterChange, siteChange.BucketSizeMinutes,
            sufficiency.Days, sufficiency.ExpectedReadingsPerDay)
            .Should().Be((12, 24, 30, 14, 288));
    }
}

/// <summary>The 400 an out-of-range value gets: a validation problem whose errors name the field.</summary>
internal static class ProblemBody
{
    public static async Task AssertRefusedAsync(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("errors").EnumerateObject().Select(e => e.Name)
            .Should().Contain(name => string.Equals(name, field, StringComparison.OrdinalIgnoreCase), body);
    }
}
