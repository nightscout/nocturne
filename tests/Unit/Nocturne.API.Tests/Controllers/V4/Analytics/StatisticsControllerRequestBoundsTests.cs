using System.Reflection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Filters;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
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

    private IHost CountedStatistics() =>
        ControllerPipelineHost.For(
            CreateController(statisticsService: new StatisticsService(TimeProvider.System)),
            configureServices: services => services.AddRequestValidation(),
            configureMvc: options =>
            {
                options.Filters.Add<JsonBodySizeFilter>();
                options.AddNocturneBindingConventions();
            });

    private static HttpContent Json(string body, string mediaType) =>
        new StringContent(body, Encoding.UTF8, MediaTypeHeaderValue.Parse(mediaType));

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/json")]
    [InlineData("application/vnd.x+json")]
    public async Task AStatisticsBody_HoldsItsMostItems_AndNoMore(string mediaType)
    {
        using var host = CountedStatistics();
        var client = host.GetTestClient();
        string Body(int items) => "[" + string.Join(',', Enumerable.Repeat("100", items)) + "]";

        using var accepted = await client.PostAsync(
            "/api/v4/statistics/basic-stats", Json(Body(StatisticsController.ComputeBodyItems), mediaType));
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);

        var refused = () => client.PostAsync(
            "/api/v4/statistics/basic-stats", Json(Body(StatisticsController.ComputeBodyItems + 1), mediaType));
        (await refused.Should().ThrowAsync<BadHttpRequestException>()).Which.StatusCode.Should().Be(413);
    }

    [Fact]
    public void ARecordThatIsNotValidated_DeclaresNoRuleThatWouldBeLost()
    {
        var nullability = new System.Reflection.NullabilityInfoContext();
        var lost = BindingConventions.RecordsWithoutRules
            .SelectMany(record => record.GetProperties())
            .Where(property => property.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>()
                is not { Condition: System.Text.Json.Serialization.JsonIgnoreCondition.Always })
            .Where(property => property.IsDefined(typeof(System.ComponentModel.DataAnnotations.ValidationAttribute), inherit: true)
                || (property.SetMethod?.IsPublic == true && !property.PropertyType.IsValueType
                    && nullability.Create(property).ReadState == System.Reflection.NullabilityState.NotNull))
            .Select(property => $"{property.DeclaringType!.Name}.{property.Name}")
            .Distinct();

        // Entry.Type reads null as sgv, and DayDataValidator requires the totals and times of a day. No
        // calculation reads a day's date or treatments, or the name of a bin.
        lost.Should().BeEquivalentTo(
            "Entry.Type", "DistributionBin.Range", "DayData.Date", "DayData.Treatments", "DayData.TreatmentSummary", "DayData.TimeInRanges");
    }

    [Fact]
    public async Task ADoseWithoutTheNameOfItsInsulin_IsAccepted()
    {
        using var host = CountedStatistics();

        using var response = await host.GetTestClient().PostAsync("/api/v4/statistics/treatment-summary",
            Json("""{"boluses":[{"insulin":1,"insulinContext":{"insulinName":null}}]}""", "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ARequestWithoutABody_IsServedWhateverItsTypeSays()
    {
        using var host = CountedStatistics();
        using var request = new HttpRequestMessage(HttpMethod.Get, SiteChangeQuery("bucketSizeMinutes", 30))
        {
            Content = Bytes([], "application/json;charset="),
        };

        using var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static HttpContent Bytes(byte[] body, string contentType)
    {
        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", contentType).Should().BeTrue();
        return content;
    }

    [Theory]
    [InlineData("application/json;;")]
    [InlineData("application/json; =")]
    [InlineData("application/json; a=b=c")]
    [InlineData("application/json garbage")]
    [InlineData("application/json, text/plain")]
    [InlineData("application/json; charset=\"utf-8\"")]
    public async Task ABodyMvcReadsAsJson_IsCounted_HoweverItsTypeIsWritten(string contentType)
    {
        using var host = CountedStatistics();
        var body = Encoding.UTF8.GetBytes(
            "[" + string.Join(',', Enumerable.Repeat("100", StatisticsController.ComputeBodyItems + 1)) + "]");

        var send = async () =>
        {
            using var response = await host.GetTestClient().PostAsync("/api/v4/statistics/basic-stats", Bytes(body, contentType));
            return response.StatusCode;
        };

        // A type MVC does not read as JSON is refused before the body is bound.
        try
        {
            (await send()).Should().BeOneOf(HttpStatusCode.UnsupportedMediaType, HttpStatusCode.BadRequest);
        }
        catch (BadHttpRequestException refused)
        {
            refused.StatusCode.Should().Be(413);
        }
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("\"utf-16\"")]
    public async Task ABodyInUtf16_IsCounted_WhateverItsTextHolds(string charset)
    {
        using var host = CountedStatistics();
        var body = "{\"x\":\"\u2200\",\"entries\":[" + string.Join(',', Enumerable.Repeat("{}", JsonBodySizeFilter.MaxObjects)) + "]}";

        var send = () => host.GetTestClient().PostAsync(
            "/api/v4/statistics/time-in-range", Bytes(Encoding.Unicode.GetBytes(body), "application/json; charset=" + charset));

        (await send.Should().ThrowAsync<BadHttpRequestException>()).Which.StatusCode.Should().Be(413);
    }

    [Theory]
    [InlineData(typeof(Entry))]
    [InlineData(typeof(Treatment))]
    [InlineData(typeof(SensorGlucose))]
    [InlineData(typeof(Bolus))]
    [InlineData(typeof(DayData))]
    [InlineData(typeof(DistributionBin))]
    public void ARecordABodyListsByTheThousand_IsNotValidatedPropertyByProperty(Type record)
    {
        using var host = CountedStatistics();

        host.Services.GetRequiredService<IModelMetadataProvider>().GetMetadataForType(record)
            .ValidateChildren.Should().BeFalse();
    }

    [Theory]
    [InlineData("""[{"treatmentSummary":null}]""")]
    [InlineData("""[{"treatmentSummary":{"totals":null}}]""")]
    [InlineData("""[{"treatmentSummary":{"totals":{"food":null}}}]""")]
    [InlineData("""[{"treatmentSummary":{"totals":{"insulin":null}}}]""")]
    [InlineData("""[{"timeInRanges":null}]""")]
    [InlineData("""[{"timeInRanges":{"percentages":null}}]""")]
    public async Task ADayWithoutTheFiguresOfAnAverage_IsRefused(string body)
    {
        using var host = ControllerPipelineHost.For(
            CreateController(statisticsService: new StatisticsService(TimeProvider.System)),
            services => services.AddSingleton<FluentValidation.IValidator<DayData>, Nocturne.API.Validators.V4.DayDataValidator>(),
            options => options.AddNocturneBindingConventions());

        using var response = await host.GetTestClient().PostAsync("/api/v4/statistics/overall-averages", Json(body, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AYearOfDosesWithTheirInsulin_IsAccepted()
    {
        using var host = CountedStatistics();
        var start = DateTimeOffset.Parse("2025-01-01T00:00:00Z");
        var times = Enumerable.Range(0, 366 * 288).Select(i => start.AddMinutes(5 * i)).ToList();
        var body = JsonSerializer.Serialize(new
        {
            entries = times.Select(timestamp => new { timestamp, mgdl = 120 }),
            boluses = times.Select(timestamp => new { timestamp, insulin = 0.05, insulinContext = new { insulinName = "Fiasp", dia = 6 } }),
            carbIntakes = times.Take(366 * 8).Select(timestamp => new { timestamp, carbs = 20 }),
        });

        using var response = await host.GetTestClient().PostAsync(
            "/api/v4/statistics/comprehensive-analytics", Json(body, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AYearOfReadings_IsAccepted()
    {
        using var host = CountedStatistics();
        var start = DateTimeOffset.Parse("2025-01-01T00:00:00Z");
        var entries = Enumerable.Range(0, 366 * 288).Select(i => new { timestamp = start.AddMinutes(5 * i), mgdl = 100 + i % 80 });

        using var response = await host.GetTestClient().PostAsync(
            "/api/v4/statistics/time-in-range", Json(JsonSerializer.Serialize(new { entries }), "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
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
