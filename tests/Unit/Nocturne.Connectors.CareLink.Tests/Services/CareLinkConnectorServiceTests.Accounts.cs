using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Services;

public partial class CareLinkConnectorServiceTests
{
    private const string OneReading = """
        {
          "currentServerTime": 1767261600000,
          "sMedicalDeviceTime": "2026-01-01T10:00:00",
          "lastMedicalDeviceDataUpdateServerTime": 1767260700000,
          "sgs": [{ "sg": 120, "datetime": "2026-01-01T09:45:00", "kind": "SG" }]
        }
        """;

    private const string PeriodicEndpoint = "https://periodic.example/data";

    private static FakeHttpHandler Account(string role) =>
        new FakeHttpHandler().On("/patient/users/me", _ => FakeHttpHandler.Json($$"""{ "id": "own-id", "role": "{{role}}" }"""));

    /// <summary>The modern data source: the country settings name an address, which answers with a payload.</summary>
    private static FakeHttpHandler WithPeriodicData(FakeHttpHandler service) => service
        .On("/patient/countries/settings", _ => FakeHttpHandler.Json($$"""{ "blePereodicDataEndpoint": "{{PeriodicEndpoint}}" }"""))
        .On(PeriodicEndpoint, _ => FakeHttpHandler.Json(OneReading));

    private static async Task<(ServiceFixture Fixture, SyncResult Result)> SyncGlucoseAsync(
        FakeHttpHandler service, string server = "EU", string? patientId = null,
        ILogger<CareLinkConnectorService>? logger = null)
    {
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler(),
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = server, PatientId = patientId },
            withPublisher: true, serviceHandler: service, logger: logger);
        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);
        return (fixture, result);
    }

    private static Dictionary<string, string> BodyOf(FakeHttpHandler service, string url) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(service.Requests.Single(r => r.Url.Contains(url)).Body)!;

    [Fact]
    public async Task SyncDataAsync_WhenTheAccountFollowsSeveral_SaysSo_AndNamesNobodyInTheErrorOrTheLog()
    {
        var logger = new ListLogger<CareLinkConnectorService>();
        var service = WithPeriodicData(Account("CARE_PARTNER"))
            .On(CareLinkConstants.Endpoints.LinkedPatients, _ => FakeHttpHandler.Json(
                """[{ "username": "followed-a" }, { "username": "followed-b" }]"""));

        var (fixture, result) = await SyncGlucoseAsync(service, logger: logger);

        fixture.PublishedGlucose.Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.CareLinkFollowsSeveral);
        logger.Errors.Should().Contain(message => message.Contains("2 linked patients"));
        result.Errors.Concat(logger.Text).Should().NotContain(text => text.Contains("followed-"));
    }

    [Theory]
    [InlineData("EU", "carelink.minimed.eu")]
    [InlineData("US", "carelink.minimed.com")]
    public async Task SyncDataAsync_ReadsTheServerOfTheAccount(string server, string host)
    {
        var service = Account("PATIENT");

        await SyncGlucoseAsync(service, server);

        service.Requests.Select(request => request.Uri!.Host).Distinct().Should().Equal(host);
    }

    /// <summary>The payload's pump uploaded a quarter of an hour before CareLink's own time, so its readings are current.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "sgs": [] }""")]
    public async Task SyncDataAsync_WhenTheMonitorAnswersWithoutReadings_StoresThoseOfThePeriodicEndpoint(string monitor)
    {
        var service = WithPeriodicData(Account("PATIENT").On("/patient/monitor/data", _ => FakeHttpHandler.Json(monitor)));

        var (fixture, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle().Which.Mgdl.Should().Be(120);
        BodyOf(service, PeriodicEndpoint).Should().Equal(new Dictionary<string, string>
        {
            ["username"] = "user@example.com",
            ["role"] = "patient",
            ["patientId"] = "own-id",
        });
    }

    [Fact]
    public async Task SyncDataAsync_WhenThePeriodicEndpointLimitsTheRate_SaysSo_ThoughTheFallbacksAreMissing()
    {
        var service = Account("PATIENT")
            .On("/patient/countries/settings", _ => FakeHttpHandler.Json("""{ "blePereodicDataEndpoint": "https://periodic.example/data" }"""))
            .On("https://periodic.example/data", _ => FakeHttpHandler.Status(HttpStatusCode.TooManyRequests))
            .On("/patient/monitor/data", _ => FakeHttpHandler.Json("{}"));

        var (_, result) = await SyncGlucoseAsync(service);

        result.Reason.Should().Be(ConnectorSyncReason.RateLimited);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheMonitorAnswersWithAHistoryAndNoLatestReading_StoresIt()
    {
        var service = Account("PATIENT").On("/patient/monitor/data", _ => FakeHttpHandler.Json(OneReading));

        var (fixture, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle().Which.Mgdl.Should().Be(120);
    }

    [Fact]
    public async Task SyncDataAsync_SendsTheTokenOfTheRunWithEveryRequest()
    {
        var service = WithPeriodicData(Account("PATIENT"));

        await SyncGlucoseAsync(service);

        service.CallsTo(PeriodicEndpoint).Should().Be(1);
        service.Requests.Select(request => request.Authorization).Distinct().Should().Equal("Bearer new-access-token");
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheDataPostRejectsTheToken_DropsIt()
    {
        var service = Account("PATIENT").On(PeriodicEndpoint, _ => FakeHttpHandler.Status(HttpStatusCode.Unauthorized));

        var (fixture, _) = await SyncGlucoseAsync(WithPeriodicData(service));

        (await fixture.TokenProvider.GetCachedSessionAsync()).Should().BeNull();
    }

    /// <summary>Read as a payload, the error body would hold no data and the endpoint after it would not be asked.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenThePeriodicEndpointAnswersAnError_AsksTheNextOne()
    {
        var service = WithPeriodicData(Account("PATIENT")
            .On(PeriodicEndpoint, _ => FakeHttpHandler.Json("""{ "message": "error" }""", HttpStatusCode.InternalServerError))
            .On("/patient/connect/data", _ => FakeHttpHandler.Json(OneReading)));

        var (fixture, _) = await SyncGlucoseAsync(service);

        fixture.PublishedGlucose.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_AsksTheConnectEndpointForTheDataOfThePresent()
    {
        var now = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var service = Account("PATIENT");
        var fixture = new ServiceFixture(new CareLinkFakeHandler(), serviceHandler: service, timeProvider: new FakeTimeProvider(now));

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        service.Requests.Single(request => request.Url.Contains("/patient/connect/data")).Url
            .Should().EndWith($"requestTime={now.ToUnixTimeMilliseconds()}");
    }

    [Theory]
    [InlineData("CARE_PARTNER")]
    [InlineData("CARE_PARTNER_OUS")]
    public async Task SyncDataAsync_ForACarePartner_AsksAsOneForThePatientThatIsSet(string role)
    {
        var service = WithPeriodicData(Account(role));

        var (fixture, _) = await SyncGlucoseAsync(service, patientId: "patient-2");

        fixture.PublishedGlucose.Should().ContainSingle();
        BodyOf(service, PeriodicEndpoint).Should().Equal(new Dictionary<string, string>
        {
            ["username"] = "user@example.com",
            ["role"] = "carepartner",
            ["patientId"] = "patient-2",
        });
    }

    [Fact]
    public async Task SyncDataAsync_ForACarePartnerWithNoPeriodicEndpoint_AsksTheVersionedOneTheSameWay()
    {
        var service = Account("CARE_PARTNER").On("/connect/carepartner/v6/display/data", _ => FakeHttpHandler.Json(OneReading));

        var (fixture, _) = await SyncGlucoseAsync(service, patientId: "patient-2");

        fixture.PublishedGlucose.Should().ContainSingle();
        BodyOf(service, "/display/data").Should().Equal(new Dictionary<string, string>
        {
            ["username"] = "user@example.com",
            ["role"] = "carepartner",
            ["patientId"] = "patient-2",
        });
    }

    [Fact]
    public async Task SyncDataAsync_ForACarePartnerOfOnePatientWithNoneSet_AsksForThatPatient()
    {
        var service = WithPeriodicData(Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Json("""[{ "username": "patient-1" }]""")));

        var (fixture, _) = await SyncGlucoseAsync(service);

        fixture.PublishedGlucose.Should().ContainSingle();
        BodyOf(service, "https://periodic.example/data")["patientId"].Should().Be("patient-1");
    }

    /// <summary>With two patients and no choice made, any pick could store another person's data.</summary>
    [Fact]
    public async Task SyncDataAsync_ForACarePartnerOfSeveralPatientsWithNoneSet_StoresNothingAndFails()
    {
        var service = WithPeriodicData(Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Json("""[{ "username": "patient-1" }, { "username": "patient-2" }]""")));

        var (fixture, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeFalse();
        fixture.PublishedGlucose.Should().BeEmpty();
        service.CallsTo(PeriodicEndpoint).Should().Be(0);
    }
}
