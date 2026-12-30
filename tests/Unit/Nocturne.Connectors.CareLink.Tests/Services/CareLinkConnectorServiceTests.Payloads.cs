using FluentAssertions;
using Moq;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Services;

public partial class CareLinkConnectorServiceTests
{
    private const string PeriodicPath = "periodic.example/data";

    /// <summary>What an <see cref="HttpClient"/> throws when its own timeout ends a request.</summary>
    private static HttpResponseMessage TimesOut(HttpRequestMessage request) =>
        throw new TaskCanceledException("The request timed out.", new TimeoutException());

    [Fact]
    public async Task SyncDataAsync_WhenTheMonitorTimesOut_StoresTheReadingsOfThePeriodicEndpoint()
    {
        var service = WithPeriodicData(Account("PATIENT").On(CareLinkConstants.Endpoints.MonitorData, TimesOut));

        var (fixture, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle();
    }

    /// <summary>Whose data an answer holds follows from the role alone, so the run stops and the next one asks again.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheUserTimesOut_StoresNothing()
    {
        var service = WithPeriodicData(new FakeHttpHandler().On(CareLinkConstants.Endpoints.UsersMe, TimesOut));

        var (fixture, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeFalse();
        fixture.PublishedGlucose.Should().BeEmpty();
    }

    [Theory]
    [InlineData(CareLinkConstants.Endpoints.CountrySettings)]
    [InlineData(PeriodicPath)]
    public async Task SyncDataAsync_WhenThePeriodicEndpointTimesOut_StoresTheReadingsOfTheConnectEndpoint(string path)
    {
        var service = WithPeriodicData(Account("PATIENT").On(path, TimesOut))
            .On(CareLinkConstants.Endpoints.ConnectData, _ => FakeHttpHandler.Json(OneReading));

        var (fixture, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_WhenOneVersionedEndpointTimesOut_StoresTheReadingsOfTheNext()
    {
        var service = Account("CARE_PARTNER")
            .On($"carepartner{CareLinkConstants.BleEndpointVersions[0]}", TimesOut)
            .On($"carepartner{CareLinkConstants.BleEndpointVersions[1]}", _ => FakeHttpHandler.Json(OneReading));

        var (fixture, result) = await SyncGlucoseAsync(service, patientId: "patient-1");

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, CareLinkConstants.Endpoints.ConnectData)]
    [InlineData(true, CareLinkConstants.Endpoints.LinkedPatients)]
    public async Task SyncDataAsync_WhenTheLastRequestTimesOut_NamesTheTimeoutAsTheCause(bool carePartner, string path)
    {
        var service = Account(carePartner ? "CARE_PARTNER" : "PATIENT").On(path, TimesOut);

        var (_, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainMatch("*No data returned from any CareLink endpoint*");
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);
    }

    [Theory]
    [InlineData(false, CareLinkConstants.Endpoints.UsersMe)]
    [InlineData(false, CareLinkConstants.Endpoints.MonitorData)]
    [InlineData(false, CareLinkConstants.Endpoints.CountrySettings)]
    [InlineData(false, PeriodicPath)]
    [InlineData(false, CareLinkConstants.Endpoints.ConnectData)]
    [InlineData(true, CareLinkConstants.Endpoints.LinkedPatients)]
    [InlineData(true, "/display/data")]
    public async Task SyncDataAsync_WhenTheCallerCancelsDuringARequest_EndsTheRun(bool carePartner, string path)
    {
        using var cancellation = new CancellationTokenSource();
        var service = new FakeHttpHandler().OnAsync(path, (_, token) =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The request does not carry the caller's token.");
        });
        service.On(CareLinkConstants.Endpoints.UsersMe, _ => FakeHttpHandler.Json(
            $$"""{ "role": "{{(carePartner ? "CARE_PARTNER" : "PATIENT")}}" }"""));
        if (path is PeriodicPath)
            WithPeriodicData(service);
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler(),
            new CareLinkConnectorConfiguration
            {
                Username = "user@example.com",
                Server = "EU",
                PatientId = path is "/display/data" ? "patient-1" : null,
            },
            serviceHandler: service);

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, cancellation.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        service.Requests[^1].Url.Should().Contain(path);
    }

    [Fact]
    public async Task SyncDataAsync_PassesOverNullRecords_AndStoresTheRest()
    {
        const string time = "2026-01-01T09:55:00";
        var config = AllTimedStepsConfiguration();
        config.SyncCarbIntake = true;
        config.SyncTempBasals = true;
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler
            {
                MonitorDataJson = $$"""
                    {
                      "currentServerTime": 1767261600000,
                      "sMedicalDeviceTime": "2026-01-01T10:00:00",
                      "sgs": [null, { "sg": 120, "datetime": "{{time}}", "kind": "SG" }],
                      "markers": [
                        null,
                        { "type": "INSULIN", "dateTime": "{{time}}", "id": 1, "bolusType": "NORMAL",
                          "programmedFastAmount": 2, "deliveredFastAmount": 2 },
                        { "type": "AUTO_BASAL_DELIVERY", "dateTime": "{{time}}", "id": 2, "bolusAmount": 0.1 }
                      ],
                      "notificationHistory": {
                        "activeNotifications": [null, { "referenceGUID": "A", "dateTime": "{{time}}", "type": "ALERT" }],
                        "clearedNotifications": [null, { "referenceGUID": "B", "dateTime": "{{time}}", "type": "ALERT" }]
                      }
                    }
                    """,
            },
            config, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [.. AllTimedStepsRequest.DataTypes, SyncDataType.TempBasals] },
            fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle();
        fixture.PublishedBoluses.Should().ContainSingle().Which.Insulin.Should().Be(2);
        fixture.PublishedTempBasals.Should().ContainSingle();
        fixture.PublishedSystemEvents.Should().HaveCount(2);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheMonitorHasOnlyNullReadings_AsksThePeriodicEndpoint()
    {
        var service = WithPeriodicData(Account("PATIENT"))
            .On(CareLinkConstants.Endpoints.MonitorData, _ => FakeHttpHandler.Json("""{"sgs":[null]}"""));

        var (fixture, _) = await SyncGlucoseAsync(service);

        fixture.PublishedGlucose.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_PassesOverANullLinkedPatient_AndReadsTheOther()
    {
        var service = WithPeriodicData(Account("CARE_PARTNER"))
            .On(CareLinkConstants.Endpoints.LinkedPatients, _ => FakeHttpHandler.Json("""[null, {"username":"patient-1"}]"""));

        var (fixture, _) = await SyncGlucoseAsync(service);

        fixture.PublishedGlucose.Should().ContainSingle();
        service.Requests.Single(request => request.Url.Contains(PeriodicPath)).Body.Should().Contain("patient-1");
    }

    [Theory]
    [InlineData("2026-01-01T20:00:00", "Australia/Brisbane")]
    [InlineData("2026-01-01T21:03:00", "Australia/Sydney")]
    public async Task SyncDataAsync_SeedsTheZoneThatFitsThePumpsClock(string pumpTime, string expected)
    {
        var timeline = new Mock<ITimezoneTimelineService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler
            {
                MonitorDataJson = $$"""
                    {
                      "currentServerTime": 1767261600000,
                      "sMedicalDeviceTime": "{{pumpTime}}",
                      "clientTimeZoneName": "Australian Eastern Standard Time",
                      "lastSG": {}
                    }
                    """,
            },
            withPublisher: true, timezoneTimeline: timeline.Object);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        timeline.Verify(t => t.EnsureOriginAsync(expected, It.IsAny<CancellationToken>()), Times.Once);
    }

    private const string WinterPayload = """
        {
          "currentServerTime": 1782864000000,
          "sMedicalDeviceTime": "2026-07-01T10:00:00",
          "clientTimeZoneName": "Australian Eastern Standard Time",
          "lastSG": {}
        }
        """;

    [Fact]
    public async Task SyncDataAsync_SeedsAGuess_WhenNothingTellsTheTwoZonesOfTheNameApart()
    {
        var timeline = new Mock<ITimezoneTimelineService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = WinterPayload }, withPublisher: true, timezoneTimeline: timeline.Object);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        timeline.Verify(t => t.EnsureGuessedOriginAsync("Australia/Sydney", "Australia/Brisbane", It.IsAny<CancellationToken>()), Times.Once);
        timeline.Verify(t => t.EnsureOriginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static IPatientRecordRepository PatientIn(string zone)
    {
        var records = new Mock<IPatientRecordRepository>();
        records.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = zone });
        return records.Object;
    }

    [Fact]
    public async Task SyncDataAsync_SeedsTheZoneThatAPersonSet_AndNotThatOfAnUploadedProfile()
    {
        var profile = new Mock<ITherapySettingsResolver>();
        profile.Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("Australia/Sydney");
        var timeline = new Mock<ITimezoneTimelineService>();

        foreach (var person in new[] { null, PatientIn("Australia/Brisbane") })
        {
            var fixture = new ServiceFixture(
                new CareLinkFakeHandler { MonitorDataJson = WinterPayload },
                withPublisher: true, timezoneTimeline: timeline.Object, therapySettings: profile.Object, patientRecords: person);
            await fixture.Service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);
        }

        timeline.Verify(t => t.EnsureGuessedOriginAsync("Australia/Sydney", "Australia/Brisbane", It.IsAny<CancellationToken>()), Times.Once);
        timeline.Verify(t => t.EnsureOriginAsync("Australia/Brisbane", It.IsAny<CancellationToken>()), Times.Once);
        timeline.Verify(t => t.EnsureOriginAsync("Australia/Sydney", It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>In 1970, where a missing time reads, Sydney had no summer time and Brisbane would pass for it.</summary>
    [Fact]
    public async Task SyncDataAsync_ComparesZonesByToday_WhenThePayloadHasNoServerTime()
    {
        var timeline = new Mock<ITimezoneTimelineService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = """{ "clientTimeZoneName": "Australia/Sydney", "lastSG": {} }""" },
            withPublisher: true, timezoneTimeline: timeline.Object, patientRecords: PatientIn("Australia/Brisbane"));

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        timeline.Verify(t => t.EnsureOriginAsync("Australia/Sydney", It.IsAny<CancellationToken>()), Times.Once);
    }
}
