using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Services;

public partial class CareLinkConnectorServiceTests
{
    /// <summary>
    /// Authentication succeeds but every data endpoint fails. A working CareLink account always
    /// returns a payload — even with no current readings — so no payload at all means the fetch
    /// failed, and the sync must say so. Reporting success marked the connector healthy while
    /// nothing reached the tenant, which is how a totally broken connector went unnoticed.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound, ConnectorSyncReason.FetchFailed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ConnectorSyncReason.SourceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, ConnectorSyncReason.RateLimited)]
    public async Task SyncDataAsync_WhenEveryDataEndpointFails_ReportsFailureNotSuccess(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        var handler = new CareLinkFakeHandler { UnmodelledStatus = status };
        var fixture = new ServiceFixture(handler);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse(
            "a sync that obtained no data from any endpoint has not succeeded");
        result.Errors.Should().ContainMatch("*No data returned from any CareLink endpoint*");
        result.Reason.Should().Be(expected);
    }

    /// <summary>An account's pump lacks some endpoints, whose 404 says nothing about why the others failed.</summary>
    [Theory]
    [InlineData("PATIENT", null, CareLinkConstants.Endpoints.MonitorData, ConnectorSyncReason.RateLimited)]
    [InlineData("PATIENT", null, CareLinkConstants.Endpoints.MonitorData, ConnectorSyncReason.SourceUnreachable)]
    [InlineData("PATIENT", null, CareLinkConstants.Endpoints.CountrySettings, ConnectorSyncReason.RateLimited)]
    [InlineData("PATIENT", null, CareLinkConstants.Endpoints.CountrySettings, ConnectorSyncReason.SourceUnreachable)]
    [InlineData("PATIENT", null, PeriodicEndpoint, ConnectorSyncReason.RateLimited)]
    [InlineData("PATIENT", null, PeriodicEndpoint, ConnectorSyncReason.AnswerUnreadable)]
    [InlineData("PATIENT", null, CareLinkConstants.Endpoints.ConnectData, ConnectorSyncReason.RateLimited)]
    [InlineData("PATIENT", null, CareLinkConstants.Endpoints.ConnectData, ConnectorSyncReason.SourceUnreachable)]
    [InlineData("PATIENT", null, CareLinkConstants.Endpoints.ConnectData, ConnectorSyncReason.AnswerUnreadable)]
    [InlineData("CARE_PARTNER", null, CareLinkConstants.Endpoints.LinkedPatients, ConnectorSyncReason.RateLimited)]
    [InlineData("CARE_PARTNER", null, CareLinkConstants.Endpoints.LinkedPatients, ConnectorSyncReason.SourceUnreachable)]
    [InlineData("CARE_PARTNER", null, CareLinkConstants.Endpoints.LinkedPatients, ConnectorSyncReason.AnswerUnreadable)]
    [InlineData("CARE_PARTNER", "patient-1", "/connect/carepartner", ConnectorSyncReason.RateLimited)]
    [InlineData("CARE_PARTNER", "patient-1", "/connect/carepartner", ConnectorSyncReason.SourceUnreachable)]
    [InlineData("CARE_PARTNER", "patient-1", "/connect/carepartner", ConnectorSyncReason.AnswerUnreadable)]
    public async Task SyncDataAsync_WhenOneEndpointNamesACause_AMissingOneDoesNotDisplaceIt(
        string role, string? patientId, string failingPath, ConnectorSyncReason cause)
    {
        var service = Account(role)
            .On(failingPath, _ => cause switch
            {
                ConnectorSyncReason.RateLimited => FakeHttpHandler.Status(HttpStatusCode.TooManyRequests),
                ConnectorSyncReason.AnswerUnreadable => FakeHttpHandler.Status(HttpStatusCode.OK, "<html>"),
                _ => throw new HttpRequestException(HttpRequestError.ConnectionError),
            })
            .On(CareLinkConstants.Endpoints.CountrySettings, _ => FakeHttpHandler.Json(
                $$"""{ "blePereodicDataEndpoint": "{{PeriodicEndpoint}}" }"""));

        var (_, result) = await SyncGlucoseAsync(service, patientId: patientId);

        result.Reason.Should().Be(cause);
    }

    /// <summary>
    /// A request Nocturne did not send is refused the same way on every endpoint, so the run stops on
    /// the first one and says why, rather than trying the rest and reporting that none answered.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenARequestIsRefused_SendsItOnceAndReportsTheRefusal()
    {
        const string refusal = "Refusing to reach 'carelink.example': the address is link-local, which no connector target should be.";
        var refusing = new FakeHttpHandler(_ => throw new OutboundRefusedException(refusal, isFinal: true));
        var fixture = new ServiceFixture(new CareLinkFakeHandler(), serviceHandler: refusing);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        refusing.Requests.Should().ContainSingle();
        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(refusal);
    }

    /// <summary>
    /// Each data endpoint that is tried in turn stops the run on a refusal, for the patient and the
    /// care partner alike.
    /// </summary>
    [Theory]
    [InlineData(false, null, CareLinkConstants.Endpoints.MonitorData)]
    [InlineData(false, null, CareLinkConstants.Endpoints.CountrySettings)]
    [InlineData(false, null, CareLinkConstants.Endpoints.ConnectData)]
    [InlineData(true, null, CareLinkConstants.Endpoints.LinkedPatients)]
    [InlineData(true, "patient-1", "/connect/carepartner")]
    public async Task SyncDataAsync_WhenADataEndpointIsRefused_SendsItOnceAndReportsTheRefusal(
        bool carePartner, string? patientId, string refusedPath)
    {
        const string refusal = "Refusing to reach 'carelink.example': the address is link-local, which no connector target should be.";
        var service = Account(carePartner ? CareLinkConstants.CarePartnerRole : "PATIENT")
            .On(refusedPath, _ => throw new OutboundRefusedException(refusal, isFinal: true));
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler(),
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", PatientId = patientId },
            serviceHandler: service);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        service.CallsTo(refusedPath).Should().Be(1);
        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(refusal);
    }

    /// <summary>The connect endpoint is a fallback, so its refusal does not stand in for the outage before it.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenAFallbackFailsForAnotherCause_KeepsTheFirst()
    {
        var service = Account("PATIENT")
            .On(CareLinkConstants.Endpoints.CountrySettings, _ => FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable))
            .On(CareLinkConstants.Endpoints.ConnectData, _ => FakeHttpHandler.Status(HttpStatusCode.Forbidden));
        var fixture = new ServiceFixture(new CareLinkFakeHandler(), serviceHandler: service);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
    }

    /// <summary>An empty monitor body is a modern pump's normal answer.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheMonitorBodyIsEmpty_DoesNotCallTheAnswerUnreadable()
    {
        var service = Account("PATIENT")
            .On(CareLinkConstants.Endpoints.MonitorData, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });
        var fixture = new ServiceFixture(new CareLinkFakeHandler(), serviceHandler: service);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.FetchFailed);
    }

    private const string PatientDataPayload = """
        {
          "metadata": { "kind": "Metadata" },
          "patientData": {
            "currentServerTime": 1767261600000,
            "pumpBatteryLevelPercent": 100,
            "sgs": [{ "sg": 120, "timestamp": "2026-01-01T10:00:00" }]
          }
        }
        """;

    [Fact]
    public async Task SyncDataAsync_WhenCareLinkSendsThePatientDataFormat_ReportsFailure()
    {
        var handler = new CareLinkFakeHandler { PeriodicDataJson = PatientDataPayload };
        var config = GlucoseOnlyConfiguration();
        config.SyncDeviceStatus = true;
        var fixture = new ServiceFixture(handler, config, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceStatus] },
            fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainMatch("*newer data format*");
        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        fixture.PublishedGlucose.Should().BeEmpty();
        fixture.PublishedDeviceStatuses.Should().BeEmpty();
    }

    /// <summary>
    /// A token CareLink has rejected must not stay cached until its nominal expiry, or every sync
    /// until then fails. Only a 401 drops it: the other failures a data endpoint returns say
    /// nothing about the token.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task SyncDataAsync_DropsTheCachedToken_OnlyWhenCareLinkRejectsIt(
        HttpStatusCode dataEndpointStatus, bool expectTokenDropped)
    {
        var handler = new CareLinkFakeHandler { UnmodelledStatus = dataEndpointStatus };
        var fixture = new ServiceFixture(handler);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        var session = await fixture.TokenProvider.GetCachedSessionAsync();
        (session == null).Should().Be(expectTokenDropped);
    }

    /// <summary>A sign-in stored whole needs no discovery, which may be down.</summary>
    [Fact]
    public async Task SyncDataAsync_RefreshesTheStoredSignIn_WithItsOwnClientAndAddress()
    {
        var handler = new CareLinkFakeHandler();
        var fixture = new ServiceFixture(handler, secrets: new Dictionary<string, string>
        {
            ["refresh_token"] = "stored-refresh-token",
            ["client_id"] = "stored-client-id",
            ["token_url"] = CareLinkFakeHandler.TokenUrl,
            ["audience"] = "stored-audience",
        });

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        handler.Requests.Should().ContainSingle(request => request.Url == CareLinkFakeHandler.TokenUrl)
            .Which.Body.Should().Contain("client_id=stored-client-id").And.Contain("refresh_token=stored-refresh-token");
        handler.Requests.Should().NotContain(request => request.Url.Contains("/discover/"));
    }

    [Theory]
    [InlineData(SyncDataType.Glucose)]
    [InlineData(SyncDataType.DeviceStatus)]
    [InlineData(SyncDataType.Boluses)]
    public async Task SyncDataAsync_WhenAPublishThrows_ReportsFailure(SyncDataType type)
    {
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoServerTime("2026-07-15T14:30:00") },
            AllTimedStepsConfiguration(), withPublisher: true,
            timezoneTimeline: TimelineService(SydneyTimeline()).Object)
        { PublishThrowsFor = type };

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [type] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("The publish failed.");
    }

    /// <summary>
    /// A rejected treatment publish must fail the sync. The bolus publish used to gate only the
    /// <c>ItemsSynced</c> counter, so a connector that reached CareLink but could not write to the
    /// tenant still reported a green sync with the treatments missing.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenBolusPublishIsRejected_ReportsFailure()
    {
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = """
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": {},
                  "markers": [
                    {
                      "type": "INSULIN",
                      "dateTime": "2026-01-01T10:00:00",
                      "id": 1,
                      "bolusType": "NORMAL",
                      "programmedFastAmount": 2.5,
                      "deliveredFastAmount": 2.5
                    }
                  ]
                }
                """
        };
        // Boluses alone, so the assertion cannot be satisfied by another step's failure. No
        // publisher is wired, so every publish is rejected.
        var fixture = new ServiceFixture(handler, new CareLinkConnectorConfiguration
        {
            Username = "user@example.com",
            Server = "EU",
            SyncGlucose = false,
            SyncDeviceStatus = false,
            SyncCarbIntake = false,
            SyncTempBasals = false,
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse("a bolus batch that never reached the tenant is not a successful sync");
        result.Errors.Should().Contain("Boluses publish failed");
    }

    /// <summary>
    /// A rejected alarm publish must fail the sync, and the next cycle offers the same alarm again.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenAlarmPublishIsRejected_ReportsFailureAndRetriesNextSync()
    {
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = """
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": {},
                  "lastAlarm": {
                    "type": "PUMP_SUSPEND",
                    "code": 816,
                    "flash": true,
                    "datetime": "2026-01-01T10:00:00"
                  }
                }
                """
        };
        var fixture = new ServiceFixture(handler, AlarmOnlyConfiguration(), withPublisher: true) { SystemEventsLand = false };

        var first = await fixture.Service.SyncDataAsync(
            new SyncRequest(), fixture.Config, CancellationToken.None);
        var second = await fixture.Service.SyncDataAsync(
            new SyncRequest(), fixture.Config, CancellationToken.None);

        first.Success.Should().BeFalse("an alarm that never reached the tenant is not a successful sync");
        first.Errors.Should().Contain("DeviceEvents publish failed");
        second.Errors.Should().Contain("DeviceEvents publish failed",
            "an alarm that was never published is offered again");
        fixture.PublishedSystemEvents.Should().HaveCount(2, "the second cycle must attempt the same alarm again");
        second.ItemsSynced[SyncDataType.DeviceEvents].Should().Be(0, "the alarm was not saved");
    }

    /// <summary>
    /// Both system-event paths — the last alarm and the notification history — are gated and counted
    /// under the DeviceEvents toggle, which a CareLink tenant that never saw the toggle has on.
    /// </summary>
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public async Task SyncDataAsync_GatesSystemEventsOnTheDeviceEventsToggle(
        bool syncDeviceEvents, int expectedCount)
    {
        var config = AlarmOnlyConfiguration();
        config.SyncDeviceEvents = syncDeviceEvents;
        var fixture = new ServiceFixture(SystemEventHandler(NotificationBeforeAlarm), config, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest(), fixture.Config, CancellationToken.None);

        result.ItemsSynced.GetValueOrDefault(SyncDataType.DeviceEvents).Should().Be(expectedCount);
        fixture.PublishedSystemEvents.Should().HaveCount(expectedCount, "a switched-off type is never handed to the publisher");
    }

    /// <summary>
    /// A payload with no sensor readings still records a zero for glucose: the tenant's sync card
    /// renders a badge per key, so a missing key reads as "never checked" rather than "checked,
    /// found nothing".
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenGlucoseIsActiveButEmpty_RecordsAnExplicitZero()
    {
        // lastSG present (so the monitor payload is used) but no sgs array, and no medical-device
        // update time.
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = """
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": {}
                }
                """
        };
        var fixture = new ServiceFixture(handler, new CareLinkConnectorConfiguration
        {
            Username = "user@example.com",
            Server = "EU",
            SyncDeviceStatus = false,
            SyncBoluses = false,
            SyncCarbIntake = false,
            SyncTempBasals = false,
            SyncDeviceEvents = false,
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Glucose] = 0,
        });
    }

    /// <summary>
    /// Every reading in the payload is counted, not merely the batch existing at all: a count that
    /// silently drops records is how a tenant comes to believe a gap in their glucose history was
    /// never uploaded.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_CountsEverySensorGlucoseRecordPublished()
    {
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = """
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": { "sg": 120, "datetime": "2026-01-01T10:00:00", "kind": "SG" },
                  "sgs": [
                    { "sg": 100, "datetime": "2026-01-01T09:50:00", "kind": "SG" },
                    { "sg": 110, "datetime": "2026-01-01T09:55:00", "kind": "SG" },
                    { "sg": 120, "datetime": "2026-01-01T10:00:00", "kind": "SG" }
                  ]
                }
                """
        };
        var fixture = new ServiceFixture(handler, GlucoseOnlyConfiguration(), withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Glucose] = 3,
        });
        fixture.PublishedGlucose.Should().HaveCount(3);
    }

    /// <summary>
    /// Device status is mapped from the same payload every cycle, so an active toggle always
    /// reports exactly the one record it published.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_CountsTheDeviceStatusItPublishes()
    {
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = """
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": {}
                }
                """
        };
        var config = GlucoseOnlyConfiguration();
        config.SyncDeviceStatus = true;
        var fixture = new ServiceFixture(handler, config, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceStatus] },
            fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().BeEquivalentTo(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Glucose] = 0,
            [SyncDataType.DeviceStatus] = 1,
        });
        fixture.PublishedDeviceStatuses.Should().ContainSingle();
    }

    /// <summary>A pump in UTC that uploaded an hour before the server's time of 10:00.</summary>
    private static CareLinkFakeHandler SilentPumpHandler(string pumpTime) => new()
    {
        MonitorDataJson = $$"""
            {
              "currentServerTime": 1767261600000,
              "sMedicalDeviceTime": "{{pumpTime}}",
              "lastMedicalDeviceDataUpdateServerTime": 1767258000000,
              "lastSG": { "sg": 120, "datetime": "2026-01-01T08:58:00", "kind": "SG" },
              "lastSGTrend": "UP",
              "sgs": [
                { "sg": 90, "datetime": "2026-01-01T01:00:00", "kind": "SG" },
                { "sg": 120, "datetime": "2026-01-01T08:58:00", "kind": "SG" }
              ]
            }
            """
    };

    private static readonly SyncRequest GlucoseRequest = new() { DataTypes = [SyncDataType.Glucose] };

    [Fact]
    public async Task SyncDataAsync_StoresTheReadingsOfAPumpThatIsSilent()
    {
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            SilentPumpHandler("2026-01-01T10:00:00"), GlucoseOnlyConfiguration(), withPublisher: true, logger: logger);

        var result = await fixture.Service.SyncDataAsync(GlucoseRequest, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int> { [SyncDataType.Glucose] = 2 });
        result.ItemsUnreadable.Should().Be(0);
        fixture.PublishedGlucose.Should().OnlyContain(sg => StoredAfterSilence.Is(sg));
        fixture.PublishedGlucose.Select(sg => (sg.Timestamp, sg.Direction)).Should().Equal(
            (new DateTime(2026, 1, 1, 8, 58, 0, DateTimeKind.Utc), GlucoseDirection.SingleUp),
            (new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc), GlucoseDirection.None));
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_WhenThePumpClockStoodStill_StoresNoReadingAndSaysHowManyItLeftOut()
    {
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            SilentPumpHandler("2026-01-01T09:00:00"), GlucoseOnlyConfiguration(), withPublisher: true, logger: logger);

        var result = await fixture.Service.SyncDataAsync(GlucoseRequest, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int> { [SyncDataType.Glucose] = 0 });
        result.ItemsUnreadable.Should().Be(2);
        fixture.PublishedGlucose.Should().BeEmpty();
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("Left out 2 readings");
    }

    [Fact]
    public async Task SyncDataAsync_WhenGlucoseIsDisabled_CountsNoReadingAsLeftOut()
    {
        var config = GlucoseOnlyConfiguration();
        config.SyncGlucose = false;
        var fixture = new ServiceFixture(SilentPumpHandler("2026-01-01T09:00:00"), config, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(GlucoseRequest, fixture.Config, CancellationToken.None);

        result.ItemsSynced.Should().BeEmpty("a type the tenant switched off is never reported");
        result.ItemsUnreadable.Should().Be(0);
    }

    [Fact]
    public async Task SyncDataAsync_KeepsWhenThePumpLastUploaded()
    {
        var store = new LevelRisePublisher();
        async Task SyncUploadedAt(long uploadedAt)
        {
            var fixture = new ServiceFixture(
                LevelsHandler(null, null, uploadedAt, "NG1234567H"), GlucoseOnlyConfiguration(), store: store);
            await fixture.Service.SyncDataAsync(GlucoseRequest, fixture.Config, CancellationToken.None);
        }
        async Task<DateTimeOffset?> Kept() => ConnectorLastUpload.FromStored(
            await store.Store.VendorAsync(DataSources.CareLinkConnector, ConnectorLastUpload.VendorStateKey))?.UploadedAt;

        await SyncUploadedAt(FirstUpload);
        (await Kept()).Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(FirstUpload));

        await SyncUploadedAt(FirstUpload + FiveMinutes);
        (await Kept()).Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(FirstUpload + FiveMinutes));

        await SyncUploadedAt(0);
        (await Kept()).Should().BeNull("the upload kept may be another patient's");

        store.Store.FailWrites = true;
        var run = () => SyncUploadedAt(FirstUpload + 2 * FiveMinutes);
        await run.Should().NotThrowAsync();
        store.Store.FailReads = true;
        await run.Should().NotThrowAsync();
    }

    private static CareLinkFakeHandler UploadHandler(long serverTime, string pumpTime, string family = "BLE") => new()
    {
        MonitorDataJson = $$"""
            {
              "currentServerTime": {{serverTime}},
              "sMedicalDeviceTime": "{{pumpTime}}",
              "lastMedicalDeviceDataUpdateServerTime": {{FirstUpload}},
              "medicalDeviceFamily": "{{family}}",
              "lastSG": {},
              "sgs": [{ "sg": 120, "datetime": "2026-01-01T08:00:00", "kind": "SG" }]
            }
            """
    };

    /// <summary>
    /// A pump in UTC uploads at 10:00 with its newest reading two hours old, and goes silent. The sync at 10:02
    /// keeps the pump time, which the one before it could not without a server time, and the one at 10:30 finds it
    /// unchanged.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_SeesBetweenTwoSyncsThatThePumpClockStoodStill()
    {
        var store = new StoringConnectorPublisher();
        async Task<SyncResult> SyncAt(int minutes, string pumpTime)
        {
            var fixture = new ServiceFixture(
                UploadHandler(FirstUpload + minutes * 60_000, pumpTime), GlucoseOnlyConfiguration(), store: store);
            return await fixture.Service.SyncDataAsync(GlucoseRequest, fixture.Config, CancellationToken.None);
        }

        var unseen = new ConnectorLastUpload(FirstUpload);
        await store.State.SetVendorAsync(
            DataSources.CareLinkConnector, ConnectorLastUpload.VendorStateKey,
            System.Text.Json.JsonSerializer.SerializeToNode(unseen), CancellationToken.None);
        (await SyncAt(2, "2026-01-01T10:00:00")).ItemsUnreadable.Should().Be(0);
        (await SyncAt(10, "2026-01-01T10:00:00")).ItemsUnreadable.Should().Be(0);

        var silent = await SyncAt(30, "2026-01-01T10:00:00");

        silent.ItemsSynced[SyncDataType.Glucose].Should().Be(0);
        silent.ItemsUnreadable.Should().Be(1);
        store.Unread.Standing.Should().BeEmpty("the reading was stored before the silence");
        (await SyncAt(30, "2026-01-01T10:28:00")).ItemsSynced[SyncDataType.Glucose].Should().Be(1, "this clock ran on");
    }

    [Fact]
    public async Task SyncDataAsync_KeepsNoPumpUploadOfAGuardianSensor()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            UploadHandler(FirstUpload, "2026-01-01T10:00:00", "Guardian Connect"), GlucoseOnlyConfiguration(), store: store);

        await fixture.Service.SyncDataAsync(GlucoseRequest, fixture.Config, CancellationToken.None);

        ((InMemoryConnectorStateStore)store.State).Vendor.Should().NotContainKey(ConnectorLastUpload.VendorStateKey);
    }

    /// <summary>
    /// A narrowed request re-pulls one type; every other type the tenant has switched on stays
    /// untouched, however much of it the payload carries.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_NarrowedRequest_SyncsOnlyTheRequestedType()
    {
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = """
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": { "sg": 120, "datetime": "2026-01-01T10:00:00", "kind": "SG" },
                  "sgs": [
                    { "sg": 120, "datetime": "2026-01-01T10:00:00", "kind": "SG" }
                  ],
                  "markers": [
                    {
                      "type": "INSULIN",
                      "dateTime": "2026-01-01T10:00:00",
                      "id": 1,
                      "bolusType": "NORMAL",
                      "programmedFastAmount": 2.5,
                      "deliveredFastAmount": 2.5
                    }
                  ]
                }
                """
        };
        // The default config leaves every type switched on, so only the request can narrow the run.
        var fixture = new ServiceFixture(handler, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        // ItemsSynced carries a key per type the run looked at, so every other type must be absent.
        result.ItemsSynced.Keys.Should().Equal(SyncDataType.Glucose);
        fixture.PublishedGlucose.Should().ContainSingle();
        fixture.PublishedDeviceStatuses.Should().BeEmpty();
    }

    [Theory]
    [InlineData(SyncDataType.Boluses, 1)]
    [InlineData(SyncDataType.CarbIntake, 0)]
    public async Task SyncDataAsync_CountsABolusWithNoDeliveredAmount(SyncDataType type, int counted)
    {
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = """
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": {},
                  "markers": [
                    { "type": "INSULIN", "dateTime": "2026-01-01T09:30:00", "id": 1,
                      "bolusType": "NORMAL", "programmedFastAmount": 2.5 },
                    { "type": "INSULIN", "dateTime": "2026-01-01T09:40:00", "id": 2,
                      "bolusType": "NORMAL", "programmedFastAmount": 2.5, "deliveredFastAmount": 0 }
                  ]
                }
                """
        };
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(handler, store: store);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [type] }, fixture.Config, CancellationToken.None);

        result.DosesUnreadable.Should().Be(counted);
        store.Stored.Values.OfType<Bolus>().Should().HaveCount(type == SyncDataType.Boluses ? 1 : 0);
    }

    /// <summary>The second payload is from another pump offset, which moves the time a marker is stored at.</summary>
    [Theory]
    [InlineData("\"id\": 1,")]
    [InlineData("")]
    public async Task SyncDataAsync_ABolusLeftOutStandsUntilASyncReadsItsAmount(string id)
    {
        string Payload(string amount, string deviceTime) => $$"""
            {
              "currentServerTime": 1767261600000,
              "sMedicalDeviceTime": "{{deviceTime}}",
              "lastSG": {},
              "markers": [{ "type": "INSULIN", "dateTime": "2026-01-01T09:30:00", {{id}} "bolusType": "NORMAL", "programmedFastAmount": 2.5{{amount}} }]
            }
            """;
        var store = new StoringConnectorPublisher();
        Task<SyncResult> SyncAsync(string payload)
        {
            var fixture = new ServiceFixture(new CareLinkFakeHandler { MonitorDataJson = payload }, store: store);
            return fixture.Service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Boluses] }, fixture.Config, CancellationToken.None);
        }

        await SyncAsync(Payload("", "2026-01-01T10:00:00"));

        var standing = store.Unread.Standing.Values.Should().ContainSingle().Subject;
        standing.Kind.Should().Be(UnreadRecordKind.Insulin);
        standing.At.Should().Be(new DateTime(2026, 1, 1, 9, 30, 0, DateTimeKind.Utc));

        await SyncAsync(Payload(", \"deliveredFastAmount\": 0", "2026-01-01T10:05:00"));

        store.Unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_AnAutomaticBasalLeftOutStandsUntilASyncReadsItsAmount()
    {
        string Payload(string amount) => $$"""
            {
              "currentServerTime": 1767261600000,
              "sMedicalDeviceTime": "2026-01-01T10:00:00",
              "lastSG": {},
              "markers": [{ "type": "AUTO_BASAL_DELIVERY", "dateTime": "2026-01-01T09:30:00", "id": 7{{amount}} }]
            }
            """;
        var store = new StoringConnectorPublisher();
        Task<SyncResult> SyncAsync(string payload, SyncDataType type)
        {
            var fixture = new ServiceFixture(new CareLinkFakeHandler { MonitorDataJson = payload }, store: store);
            return fixture.Service.SyncDataAsync(new SyncRequest { DataTypes = [type] }, fixture.Config, CancellationToken.None);
        }

        (await SyncAsync(Payload(""), SyncDataType.TempBasals)).DosesUnreadable.Should().Be(1);
        var standing = store.Unread.Standing.Values.Should().ContainSingle().Subject;
        standing.Kind.Should().Be(UnreadRecordKind.Insulin);
        standing.At.Should().Be(new DateTime(2026, 1, 1, 9, 30, 0, DateTimeKind.Utc));

        await SyncAsync(Payload(", \"bolusAmount\": 0"), SyncDataType.Boluses);
        store.Unread.Standing.Should().ContainSingle("a sync without temp basals reads none");

        await SyncAsync(Payload(", \"bolusAmount\": 0"), SyncDataType.TempBasals);
        store.Unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_SecondSyncOfTheSamePayload_StoresNoNewRowOfAnyType()
    {
        var store = new StoringConnectorPublisher();
        var handler = new CareLinkFakeHandler
        {
            MonitorDataJson = $$"""
                {
                  "currentServerTime": 1767261600000,
                  "sMedicalDeviceTime": "2026-01-01T10:00:00",
                  "lastSG": { "sg": 120, "datetime": "2026-01-01T10:00:00", "kind": "SG" },
                  "sgs": [
                    { "sg": 100, "datetime": "2026-01-01T09:50:00", "kind": "SG" },
                    { "sg": 120, "datetime": "2026-01-01T10:00:00", "kind": "SG" }
                  ],
                  "markers": [
                    {
                      "type": "INSULIN", "dateTime": "2026-01-01T09:30:00", "id": 1,
                      "bolusType": "NORMAL", "programmedFastAmount": 2.5, "deliveredFastAmount": 2.5
                    },
                    { "type": "MEAL", "dateTime": "2026-01-01T09:30:00", "amount": 40, "index": 5 },
                    { "type": "AUTO_BASAL_DELIVERY", "dateTime": "2026-01-01T09:40:00", "bolusAmount": 0.275 }
                  ],
                  "lastAlarm": { "type": "PUMP_SUSPEND", "code": 816, "flash": true, "datetime": "{{AlarmDateTime}}" },
                  "notificationHistory": {
                    "activeNotifications": [
                      {
                        "referenceGUID": "11111111-1111-1111-1111-111111111111",
                        "triggeredDateTime": "{{NotificationBeforeAlarm}}",
                        "type": "ALERT", "faultId": 105, "messageId": "BC_SID_LOW_RESERVOIR"
                      }
                    ]
                  }
                }
                """
        };
        var fixture = new ServiceFixture(handler, store: store);

        (await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Config, CancellationToken.None))
            .Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        (await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Config, CancellationToken.None))
            .Success.Should().BeTrue();

        stored.Select(k => k.Type).Distinct().Should().Contain(
            [nameof(SensorGlucose), nameof(Bolus), nameof(CarbIntake), nameof(TempBasal), nameof(SystemEvent), nameof(DeviceStatus)]);
        // The service holds no record of what it published: the second sync offers the alarm again
        // and the store's key decides, so one event is held per alarm and per notification.
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
        store.Stored.Keys.Count(k => k.Type == nameof(SystemEvent)).Should().Be(2);
        store.Stored.Values.OfType<SystemEvent>().Count(e => e.Code == "816").Should().Be(1);
    }

    private static CareLinkFakeHandler LevelsHandler(
        double? units, int? batteryPercent, long uploadedAt, string serial, bool withBolus = false)
    {
        var reservoir = units is { } u
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $", \"reservoirRemainingUnits\": {u}")
            : "";
        var battery = batteryPercent is { } b ? $", \"medicalDeviceBatteryLevelPercent\": {b}" : "";
        var bolus = withBolus
            ? """
              , "markers": [{ "type": "INSULIN", "dateTime": "2026-01-01T09:30:00", "id": 1,
                "bolusType": "NORMAL", "programmedFastAmount": 2.5, "deliveredFastAmount": 2.5 }]
              """
            : "";
        return new CareLinkFakeHandler
        {
            MonitorDataJson = $$"""
                {
                  "currentServerTime": {{uploadedAt}},
                  "sMedicalDeviceTime": "{{DateTimeOffset.FromUnixTimeMilliseconds(uploadedAt):yyyy-MM-ddTHH:mm:ss}}",
                  "lastMedicalDeviceDataUpdateServerTime": {{uploadedAt}},
                  "medicalDeviceFamily": "BLE",
                  "medicalDeviceSerialNumber": "{{serial}}",
                  "lastSG": {}{{reservoir}}{{battery}}{{bolus}}
                }
                """
        };
    }

    private static CareLinkConnectorConfiguration DeviceEventsOnlyConfiguration(
        bool syncDeviceEvents = true, bool syncBoluses = false) => new()
        {
            Username = "user@example.com",
            Server = "EU",
            SyncGlucose = false,
            SyncDeviceStatus = false,
            SyncBoluses = syncBoluses,
            SyncCarbIntake = false,
            SyncTempBasals = false,
            SyncDeviceEvents = syncDeviceEvents,
        };

    private static async Task<SyncResult> SyncAsync(
        IConnectorPublisher store, double? units, long uploadedAt,
        bool syncDeviceEvents = true, string serial = "NG1234567H", int? batteryPercent = null,
        bool withBolus = false)
    {
        var fixture = new ServiceFixture(
            LevelsHandler(units, batteryPercent, uploadedAt, serial, withBolus),
            DeviceEventsOnlyConfiguration(syncDeviceEvents, syncBoluses: withBolus),
            store: store);
        return await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Config, CancellationToken.None);
    }

    private const long FirstUpload = 1767261600000;
    private const long FiveMinutes = 300_000;

    /// <summary>
    /// The service is created per sync, so the earlier level has to come back from the connector's
    /// stored state for a rise to be seen at all.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheReservoirLevelRisesBetweenSyncs_PublishesOneReservoirChange()
    {
        var store = new StoringConnectorPublisher();

        await SyncAsync(store, 12, FirstUpload);
        store.Stored.Values.OfType<DeviceEvent>().Should().BeEmpty("one reading shows no change");

        await SyncAsync(store, 300, FirstUpload + FiveMinutes);
        await SyncAsync(store, 300, FirstUpload + FiveMinutes);
        await SyncAsync(store, 299, FirstUpload + 2 * FiveMinutes);

        var change = store.Stored.Values.OfType<DeviceEvent>().Should().ContainSingle().Subject;
        change.EventType.Should().Be(DeviceEventType.ReservoirChange);
        change.Mills.Should().Be(FirstUpload);
        store.Offered[nameof(DeviceEvent)].Should().Be(1, "later syncs see no further rise");
    }

    /// <summary>
    /// A 780G captured through a reservoir change: the pump reports 0 U while it rewinds, then the
    /// filled reservoir. The change is dated at the last reading of the old reservoir, 26 seconds
    /// before the rewind began.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_ThroughARewindThatReportsZero_PublishesOneChangeAtTheLastLevelOfTheOldReservoir()
    {
        var publisher = new LevelRisePublisher();
        var lastOldLevel = new DateTimeOffset(2026, 11, 30, 13, 47, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var rewinding = new DateTimeOffset(2026, 11, 30, 13, 48, 37, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var filled = new DateTimeOffset(2026, 11, 30, 13, 52, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        await SyncAsync(publisher, 51.8, lastOldLevel);
        await SyncAsync(publisher, 0, rewinding);
        await SyncAsync(publisher, 280.1, filled);

        publisher.Published.Should().ContainSingle().Which.Change.Mills.Should().Be(lastOldLevel);
    }

    /// <summary>The captured reservoir change above, beside a battery that read 0 % in one upload between two full ones.</summary>
    [Fact]
    public async Task SyncDataAsync_ThroughUploadsThatReportZero_PublishesEachStatusWithoutThatLevel()
    {
        var store = new StoringConnectorPublisher();
        var first = new DateTimeOffset(2026, 11, 30, 13, 47, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        foreach (var (units, percent, minutes) in new[] { (51.8, 100, 0), (0, 0, 2), (280.1, 100, 6) })
        {
            var fixture = new ServiceFixture(
                LevelsHandler(units, percent, first + minutes * 60_000L, "NG1234567H"), DeviceEventsOnlyConfiguration(), store: store);
            fixture.Config.SyncDeviceStatus = true;
            (await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Config, CancellationToken.None)).Success.Should().BeTrue();
        }

        store.Stored.Values.OfType<DeviceStatus>().OrderBy(s => s.Mills)
            .Select(s => (s.Pump!.Reservoir, s.Pump.Battery!.Percent))
            .Should().Equal((51.8, 100), (null, null), (280.1, 100));
        store.Stored.Values.OfType<DeviceEvent>().Should().ContainSingle().Which.EventType.Should().Be(DeviceEventType.ReservoirChange);
    }

    [Fact]
    public async Task SyncDataAsync_WithDeviceEventsSwitchedOff_PublishesNoReservoirChangeAndRemembersNoLevel()
    {
        var store = new StoringConnectorPublisher();

        await SyncAsync(store, 12, FirstUpload, syncDeviceEvents: false);
        await SyncAsync(store, 300, FirstUpload + FiveMinutes, syncDeviceEvents: false);

        store.Offered.Should().NotContainKey(nameof(DeviceEvent));
        var state = (InMemoryConnectorStateStore)store.State;
        state.Vendor.Should().NotContainKey(CareLinkLevelRise.Reservoir.StateKey)
            .And.NotContainKey(CareLinkLevelRise.PumpBattery.StateKey);
    }

    /// <summary>A care partner who switches patient, or a replaced pump, shows another pump's level.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenAnotherPumpReportsAHigherLevel_PublishesNothingAndFollowsThatPump()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 40, FirstUpload, serial: "PUMP-A");
        await SyncAsync(publisher, 150, FirstUpload + FiveMinutes, serial: "PUMP-B");
        publisher.Published.Should().BeEmpty();

        await SyncAsync(publisher, 300, FirstUpload + 2 * FiveMinutes, serial: "PUMP-B");
        publisher.Published.Should().ContainSingle().Which.Change.Mills.Should().Be(FirstUpload + FiveMinutes);
    }

    /// <summary>
    /// A source with no treatments stored publishes its treatment family as a backfill, which starts
    /// no tracker. A reservoir change is never history.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_PublishesTheReservoirChangeAsALiveWrite_WhenTheSourceHasStoredNoTreatments()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 12, FirstUpload);
        await SyncAsync(publisher, 300, FirstUpload + FiveMinutes);

        publisher.Published.Should().ContainSingle().Which.Origin.Should().Be(WriteOrigin.Live);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheReservoirChangeIsRejected_FailsAndOffersTheSameChangeNextSync()
    {
        var publisher = new LevelRisePublisher { Accepts = false };

        await SyncAsync(publisher, 12, FirstUpload);
        var rejected = await SyncAsync(publisher, 300, FirstUpload + FiveMinutes);
        publisher.Accepts = true;
        var accepted = await SyncAsync(publisher, 298, FirstUpload + 2 * FiveMinutes);

        rejected.Success.Should().BeFalse();
        rejected.Errors.Should().Contain("DeviceEvents publish failed");
        accepted.Success.Should().BeTrue();
        publisher.Published.Should().HaveCount(2);
        publisher.Published[1].Change.SyncIdentifier.Should().Be(publisher.Published[0].Change.SyncIdentifier);
        publisher.Published[1].Change.Mills.Should().Be(publisher.Published[0].Change.Mills);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheReservoirChangePublishThrows_FailsAndOffersTheChangeNextSync()
    {
        var publisher = new LevelRisePublisher { Fault = new InvalidOperationException("The device event publish failed.") };

        await SyncAsync(publisher, 12, FirstUpload);
        publisher.ThrowsOn = DeviceEventType.ReservoirChange;
        var failed = await SyncAsync(publisher, 300, FirstUpload + FiveMinutes);
        publisher.ThrowsOn = null;
        await SyncAsync(publisher, 299, FirstUpload + 2 * FiveMinutes);

        failed.Success.Should().BeFalse();
        publisher.Published.Should().ContainSingle().Which.Change.Mills.Should().Be(FirstUpload);
    }

    [Fact]
    public async Task SyncDataAsync_WhenAnOlderUploadArrivesAgain_RecordsNoSecondReservoirChange()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 12, FirstUpload);
        await SyncAsync(publisher, 11, FirstUpload + FiveMinutes);
        await SyncAsync(publisher, 300, FirstUpload + 2 * FiveMinutes);
        await SyncAsync(publisher, 12, FirstUpload);
        await SyncAsync(publisher, 299, FirstUpload + 3 * FiveMinutes);

        publisher.Published.Should().ContainSingle().Which.Change.Mills.Should().Be(FirstUpload + FiveMinutes);
    }

    /// <summary>
    /// The store updates a record offered again under its key in place, so a time that moved with
    /// each offer would move the stored change away from the tracker run it started.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheLevelCouldNotBeRemembered_OffersTheChangeAgainWithTheSameTime()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 12, FirstUpload);
        publisher.Store.FailWrites = true;
        await SyncAsync(publisher, 300, FirstUpload + FiveMinutes);
        await SyncAsync(publisher, 298, FirstUpload + 2 * FiveMinutes);

        publisher.Published.Should().HaveCount(2);
        publisher.Published.Select(p => p.Change.SyncIdentifier).Distinct().Should().ContainSingle();
        publisher.Published.Select(p => p.Change.Mills).Distinct().Should().Equal(FirstUpload);
    }

    /// <summary>
    /// A level read as absent would be replaced by the new one, and the rise from the level before
    /// it would never be seen.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheLastLevelCannotBeRead_KeepsItAndSeesTheRiseNextSync()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 12, FirstUpload);
        publisher.Store.FailReads = true;
        (await SyncAsync(publisher, 300, FirstUpload + FiveMinutes)).Success.Should().BeTrue();
        publisher.Published.Should().BeEmpty();

        publisher.Store.FailReads = false;
        await SyncAsync(publisher, 298, FirstUpload + 2 * FiveMinutes);

        publisher.Published.Should().ContainSingle().Which.Change.Mills.Should().Be(FirstUpload);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheRiseIsSeenAcrossTooLongAGap_PublishesNothing()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 12, FirstUpload);
        await SyncAsync(publisher, 300, FirstUpload + 13 * FiveMinutes);
        await SyncAsync(publisher, 299, FirstUpload + 14 * FiveMinutes);

        publisher.Published.Should().BeEmpty();
    }

    /// <summary>
    /// A reservoir reading stored under <c>reservoir:last</c> in the shape
    /// <c>{units, observedAt, pump}</c> is not read: as a level it would read zero, and the first
    /// poll would record a refill.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WithAReservoirReadingStoredInTheEarlierShape_PublishesNothingAndRemembersTheLevel()
    {
        var publisher = new LevelRisePublisher();
        await publisher.Store.SetVendorAsync("CareLink", "reservoir:last",
            System.Text.Json.Nodes.JsonNode.Parse($$"""{"units": 12, "observedAt": {{FirstUpload}}, "pump": "NG1234567H"}"""));

        (await SyncAsync(publisher, 300, FirstUpload + FiveMinutes)).Success.Should().BeTrue();
        await SyncAsync(publisher, 299, FirstUpload + 2 * FiveMinutes);

        publisher.Published.Should().BeEmpty();
        (await publisher.Store.VendorAsync("CareLink", CareLinkLevelRise.Reservoir.StateKey))
            .Should().NotBeNull();
    }

    /// <summary>The stored level outlives the release that wrote it, so its key and its field names are fixed.</summary>
    [Theory]
    [InlineData("reservoir:level", 180, 178, null, null)]
    [InlineData("reservoir:level", 12, 300, null, DeviceEventType.ReservoirChange)]
    [InlineData("pump-battery:level", 50, null, 100, DeviceEventType.PumpBatteryChange)]
    [InlineData("pump-battery:level", 0, null, 100, null)]
    public async Task SyncDataAsync_ComparesTheLevelWithTheOneAnEarlierReleaseStored(
        string key, int stored, int? units, int? batteryPercent, DeviceEventType? expected)
    {
        var publisher = new LevelRisePublisher();
        await publisher.Store.SetVendorAsync("CareLink", key,
            System.Text.Json.Nodes.JsonNode.Parse($$"""{"level": {{stored}}, "observedAt": {{FirstUpload}}, "pump": "NG1234567H"}"""));

        await SyncAsync(publisher, units, FirstUpload + FiveMinutes, batteryPercent: batteryPercent);

        (DeviceEventType, long)[] changes = expected is { } type ? [(type, FirstUpload)] : [];
        publisher.Published.Select(p => (p.Change.EventType, p.Change.Mills)).Should().Equal(changes);
    }

    [Theory]
    [InlineData(25, true)]
    [InlineData(100, false)]
    public async Task SyncDataAsync_MeasuresTheRiseFromTheLevelStoredWithAZero(int levelBeforeZero, bool changed)
    {
        var publisher = new LevelRisePublisher();
        await publisher.Store.SetVendorAsync("CareLink", "pump-battery:level", System.Text.Json.Nodes.JsonNode.Parse(
            $$"""{"level": 0, "observedAt": {{FirstUpload}}, "pump": "NG1234567H", "levelBeforeZero": {{levelBeforeZero}}}"""));

        await SyncAsync(publisher, 150, FirstUpload + FiveMinutes, batteryPercent: 100);

        publisher.Published.Should().HaveCount(changed ? 1 : 0);
    }

    /// <summary>The captured swap of <see cref="CareLinkLevelRise.MinimumRisePercent"/>.</summary>
    [Fact]
    public async Task SyncDataAsync_ThroughTheCapturedBatterySwap_PublishesOneLivePumpBatteryChangeAtTheFiftyPercentReading()
    {
        var publisher = new LevelRisePublisher();
        const long FourMinutes = 240_000;

        await SyncAsync(publisher, 150, FirstUpload, batteryPercent: 50);
        await SyncAsync(publisher, 149.5, FirstUpload + FourMinutes, batteryPercent: 100);
        await SyncAsync(publisher, 149, FirstUpload + FourMinutes + FiveMinutes, batteryPercent: 100);

        var (change, origin) = publisher.Published.Should().ContainSingle().Subject;
        change.EventType.Should().Be(DeviceEventType.PumpBatteryChange);
        change.Mills.Should().Be(FirstUpload);
        origin.Should().Be(WriteOrigin.Live);
    }

    /// <summary>
    /// A cell that ran down to 0% and sat there for longer than <see cref="CareLinkLevelRise.MaxGap"/>
    /// before the swap: the level it fell from is too old to date the swap across, the zero is not.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheBatterySitsAtZeroBeforeTheSwap_PublishesOneChangeAtTheLastZeroReading()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 150, FirstUpload, batteryPercent: 25);
        var lastZero = FirstUpload;
        for (var upload = FirstUpload + FiveMinutes; upload <= FirstUpload + 19 * FiveMinutes; upload += FiveMinutes)
        {
            await SyncAsync(publisher, 150, upload, batteryPercent: 0);
            lastZero = upload;
        }

        await SyncAsync(publisher, 150, lastZero + FiveMinutes, batteryPercent: 100);

        var (change, _) = publisher.Published.Should().ContainSingle().Subject;
        change.EventType.Should().Be(DeviceEventType.PumpBatteryChange);
        change.Mills.Should().Be(lastZero);
    }

    private static async Task<List<long>> BatteryChangeMinutesAsync(params (int Minute, int Percent)[] uploads)
    {
        var publisher = new LevelRisePublisher();
        foreach (var (minute, percent) in uploads)
            await SyncAsync(publisher, 150, FirstUpload + minute * 60_000L, batteryPercent: percent);

        publisher.Published.Should().OnlyContain(p => p.Change.EventType == DeviceEventType.PumpBatteryChange);
        return publisher.Published.Select(p => (p.Change.Mills - FirstUpload) / 60_000).ToList();
    }

    /// <summary>A zero between two readings of one high level is a gap in the uploads, however long it lasts.</summary>
    [Theory]
    [InlineData(100, 1, 100)]
    [InlineData(100, 30, 100)]
    [InlineData(75, 1, 100)]
    [InlineData(55, 1, 92)]
    public async Task SyncDataAsync_WhenTheBatteryReadsZeroBetweenTwoHighLevels_PublishesNothing(
        int before, int zeros, int after)
    {
        (int, int)[] uploads =
            [(0, before), .. Enumerable.Range(1, zeros).Select(i => (i * 5, 0)), (zeros * 5 + 5, after), (zeros * 5 + 10, after)];

        (await BatteryChangeMinutesAsync(uploads)).Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheBatteryReadsZeroAgainAndAgain_PublishesNothing() =>
        (await BatteryChangeMinutesAsync((0, 100), (5, 0), (10, 100), (15, 0), (20, 0), (25, 100))).Should().BeEmpty();

    [Fact]
    public async Task SyncDataAsync_WhenALowBatteryIsReplaced_PublishesTheChangeWithTheFirstHighReading() =>
        (await BatteryChangeMinutesAsync((0, 25), (5, 25), (35, 25), (40, 100))).Should().Equal(35);

    [Fact]
    public async Task SyncDataAsync_WhenALowBatteryReadsZeroDuringItsSwap_PublishesTheChange() =>
        (await BatteryChangeMinutesAsync((0, 50), (5, 0), (10, 100))).Should().Equal(5);

    [Fact]
    public async Task SyncDataAsync_WhenTheBatteryIsReplacedAfterAGapThatReadZero_PublishesOnlyTheRealChange() =>
        (await BatteryChangeMinutesAsync((0, 75), (5, 0), (10, 75), (15, 50), (20, 100))).Should().Equal(15);

    [Fact]
    public async Task SyncDataAsync_WhenTheFirstReadingsAreZero_PublishesNothing() =>
        (await BatteryChangeMinutesAsync((0, 0), (5, 0), (10, 100), (15, 100))).Should().BeEmpty();

    /// <summary>
    /// Uploads that stop for hours before the zeros or among them: the level before says whether the cell was
    /// replaced, and the last zero says when.
    /// </summary>
    [Theory]
    [InlineData(25, true)]
    [InlineData(100, false)]
    public async Task SyncDataAsync_WhenTheUploadsStopAroundTheZeros_StillComparesWithTheLevelBeforeThem(int before, bool changed)
    {
        long[] expected = changed ? [300] : [];

        (await BatteryChangeMinutesAsync((0, before), (300, 0), (305, 100))).Should().Equal(expected);
        (await BatteryChangeMinutesAsync((0, before), (5, 0), (300, 0), (305, 100))).Should().Equal(expected);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheUploadsStopBetweenTheLastZeroAndTheHighReading_PublishesNothing() =>
        (await BatteryChangeMinutesAsync((0, 25), (5, 0), (66, 100), (70, 100))).Should().BeEmpty();

    /// <summary>The state is written only after the change, so a change that failed is offered again as itself.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenAChangeAfterAZeroIsRejected_OffersTheSameChangeNextSync()
    {
        var publisher = new LevelRisePublisher();
        await SyncAsync(publisher, 150, FirstUpload, batteryPercent: 25);
        await SyncAsync(publisher, 150, FirstUpload + FiveMinutes, batteryPercent: 0);
        publisher.Accepts = false;
        await SyncAsync(publisher, 150, FirstUpload + 2 * FiveMinutes, batteryPercent: 100);
        publisher.Accepts = true;
        await SyncAsync(publisher, 150, FirstUpload + 3 * FiveMinutes, batteryPercent: 100);

        publisher.Published.Should().HaveCount(2);
        publisher.Published.Select(p => p.Change.SyncIdentifier).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_WhenAnotherPumpReadsZeroFirst_PublishesNothing()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 150, FirstUpload, batteryPercent: 25, serial: "PUMP-A");
        await SyncAsync(publisher, 150, FirstUpload + FiveMinutes, batteryPercent: 0, serial: "PUMP-B");
        await SyncAsync(publisher, 150, FirstUpload + 2 * FiveMinutes, batteryPercent: 100, serial: "PUMP-B");

        publisher.Published.Should().BeEmpty();
    }

    /// <summary>The steps of one poll are independent: a reservoir change that fails stops neither.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncDataAsync_WhenTheReservoirChangeFails_StillPublishesTheBatteryChangeAndTheTreatments(bool throws)
    {
        var publisher = new LevelRisePublisher();
        await SyncAsync(publisher, 12, FirstUpload, batteryPercent: 50);
        if (throws)
            publisher.ThrowsOn = DeviceEventType.ReservoirChange;
        else
            publisher.Refuses = DeviceEventType.ReservoirChange;

        var result = await SyncAsync(publisher, 300, FirstUpload + FiveMinutes, batteryPercent: 100, withBolus: true);

        result.Success.Should().BeFalse();
        publisher.Published.Select(p => p.Change.EventType).Should().Contain(DeviceEventType.PumpBatteryChange);
        publisher.Boluses.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheReservoirAndTheBatteryRiseInOnePoll_PublishesBothChanges()
    {
        var publisher = new LevelRisePublisher();

        await SyncAsync(publisher, 12, FirstUpload, batteryPercent: 50);
        await SyncAsync(publisher, 300, FirstUpload + FiveMinutes, batteryPercent: 100);

        publisher.Published.Select(p => p.Change.EventType).Should()
            .BeEquivalentTo([DeviceEventType.ReservoirChange, DeviceEventType.PumpBatteryChange]);
        publisher.Published.Should().OnlyContain(p => p.Change.Mills == FirstUpload && p.Origin == WriteOrigin.Live);
    }

    /// <summary>
    /// A publisher that records each device event with its origin and each bolus, and can refuse a
    /// device event or throw on it.
    /// </summary>
    private sealed class LevelRisePublisher : IConnectorPublisher
    {
        private readonly Mock<IDevicePublisher> _device = new();
        private readonly Mock<ITreatmentPublisher> _treatments = new();

        internal LevelRisePublisher()
        {
            _device
                .Setup(p => p.PublishDeviceEventsAsync(
                    It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns<IEnumerable<DeviceEvent>, string, WriteOrigin, CancellationToken>((batch, _, origin, _) =>
                {
                    var changes = batch.ToList();
                    if (changes.Any(change => change.EventType == ThrowsOn))
                        throw Fault;

                    Published.AddRange(changes.Select(change => (change, origin)));
                    return Task.FromResult(Accepts && !changes.Any(change => change.EventType == Refuses));
                });
            _treatments
                .Setup(p => p.PublishBolusesAsync(
                    It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns<IEnumerable<Bolus>, string, WriteOrigin, CancellationToken>((batch, _, _, _) =>
                {
                    Boluses.AddRange(batch);
                    return Task.FromResult(true);
                });
        }

        internal bool Accepts { get; set; } = true;
        internal DeviceEventType? Refuses { get; set; }
        internal DeviceEventType? ThrowsOn { get; set; }
        internal Exception Fault { get; init; } = new HttpRequestException("The device event publish failed.");
        internal List<(DeviceEvent Change, WriteOrigin Origin)> Published { get; } = [];
        internal List<Bolus> Boluses { get; } = [];
        internal FaultingStateStore Store { get; } = new();

        public bool IsAvailable => true;
        public IGlucosePublisher Glucose { get; } = Mock.Of<IGlucosePublisher>();
        public ITreatmentPublisher Treatments => _treatments.Object;
        public IDevicePublisher Device => _device.Object;
        public IMetadataPublisher Metadata { get; } = Mock.Of<IMetadataPublisher>();

        public ICopiedRecords Copied { get; } = new NothingCopied();
        public IConnectorStateStore State => Store;
        public IUnreadRecordKeeper Unread { get; } = new InMemoryUnreadRecordKeeper();
        public int SkippedDeleted => 0;
        public int Refused => 0;
        public int HeldByAnotherSource => 0;
    }

    /// <summary>A state store whose vendor reads or writes can be made to fail as an unreachable store does.</summary>
    private sealed class FaultingStateStore : IConnectorStateStore
    {
        private readonly InMemoryConnectorStateStore _inner = new();

        internal bool FailReads { get; set; }
        internal bool FailWrites { get; set; }

        private static ConnectorStoreUnavailableException Unavailable() =>
            new("The store is unreachable.", new TimeoutException());

        public Task<IReadOnlyDictionary<string, DateTime>> ResumeAsync(
            string source, CancellationToken cancellationToken = default) =>
            _inner.ResumeAsync(source, cancellationToken);

        public Task SetResumeAsync(
            string source, IReadOnlyDictionary<string, DateTime?> changes, CancellationToken cancellationToken = default) =>
            _inner.SetResumeAsync(source, changes, cancellationToken);

        public Task<System.Text.Json.Nodes.JsonNode?> VendorAsync(
            string source, string key, CancellationToken cancellationToken = default) =>
            FailReads ? throw Unavailable() : _inner.VendorAsync(source, key, cancellationToken);

        public Task SetVendorAsync(
            string source, string key, System.Text.Json.Nodes.JsonNode? value, CancellationToken cancellationToken = default) =>
            FailWrites ? throw Unavailable() : _inner.SetVendorAsync(source, key, value, cancellationToken);

        public Task ClearAsync(string source, ConnectorStateSlots slots, CancellationToken cancellationToken = default) =>
            _inner.ClearAsync(source, slots, cancellationToken);
    }

    /// <summary>Leaves only the glucose step able to publish.</summary>
    private static CareLinkConnectorConfiguration GlucoseOnlyConfiguration() => new()
    {
        Username = "user@example.com",
        Server = "EU",
        SyncDeviceStatus = false,
        SyncBoluses = false,
        SyncCarbIntake = false,
        SyncTempBasals = false,
        SyncDeviceEvents = false,
    };

    private const string AlarmDateTime = "2026-01-01T10:00:00";
    private const string NotificationBeforeAlarm = "2026-01-01T09:55:00";

    /// <summary>A payload feeding both system-event paths: the last alarm and one notification.</summary>
    private static CareLinkFakeHandler SystemEventHandler(string notificationDateTime) => new()
    {
        // Server time equals the alarm time, so no pump offset is applied and the strings are UTC.
        MonitorDataJson = $$"""
            {
              "currentServerTime": 1767261600000,
              "sMedicalDeviceTime": "2026-01-01T10:00:00",
              "lastSG": {},
              "lastAlarm": {
                "type": "PUMP_SUSPEND",
                "code": 816,
                "flash": true,
                "datetime": "{{AlarmDateTime}}"
              },
              "notificationHistory": {
                "activeNotifications": [
                  {
                    "referenceGUID": "11111111-1111-1111-1111-111111111111",
                    "triggeredDateTime": "{{notificationDateTime}}",
                    "type": "ALERT",
                    "faultId": 105,
                    "messageId": "BC_SID_LOW_RESERVOIR"
                  }
                ]
              }
            }
            """
    };

    /// <summary>
    /// A run that never got past authentication reports the shared failure shape: the token
    /// provider's reason in both <c>Message</c>, for the tenant's sync card, and <c>Errors</c>, which
    /// is what gets persisted as the connector's last error. CareLink authenticates inside
    /// its own sync body, so it has to opt into that shape rather than inherit it.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenAuthenticationFails_ReportsTheSharedFailureShape()
    {
        // A token response carrying no access token leaves the connector unauthenticated.
        var fixture = new ServiceFixture(new CareLinkFakeHandler { TokenResponseJson = "{}" });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(fixture.TokenProvider.SignInFailureReason);
        result.Errors.Should().ContainSingle().Which.Should().Be(result.Message);
    }

    /// <summary>
    /// A refresh token CareLink rotates during a sync is the connector's own write: it must take the
    /// runtime path, which empties no cache, and the cached session already holds the rotated token,
    /// so the next sync signs in without a second refresh.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_StoresARotatedRefreshTokenAsARuntimeWrite_AndTheNextSyncReusesTheSession()
    {
        var handler = new CareLinkFakeHandler { MonitorDataJson = """{"currentServerTime":1767261600000,"lastSG":{}}""" };
        var fixture = new ServiceFixture(handler);
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        fixture.Secrets.Saved.Should().ContainSingle().Which.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["refreshToken"] = "rotated-refresh-token",
            ["refreshTokenUsername"] = "user@example.com",
            ["client_id"] = CareLinkFakeHandler.ClientId,
            ["token_url"] = CareLinkFakeHandler.TokenUrl,
            ["audience"] = CareLinkFakeHandler.Audience,
        });
        fixture.ConfigService.Verify(s => s.SaveSecretsAsync(
            It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(),
            It.IsAny<string?>(), It.IsAny<Nocturne.Core.Contracts.Connectors.ConnectorSecretSaver?>(), It.IsAny<CancellationToken>()), Times.Never);
        handler.Requests.Count(r => r.Url == CareLinkFakeHandler.TokenUrl).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_KeepsTheRotatedRefreshToken_WhenNoReadableDataArrives(bool patientDataFormat)
    {
        var handler = patientDataFormat
            ? new CareLinkFakeHandler { PeriodicDataJson = PatientDataPayload }
            : new CareLinkFakeHandler();
        var fixture = new ServiceFixture(handler);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        fixture.ConfigService.Verify(s => s.SaveRuntimeSecretsAsync(
            "CareLink",
            It.IsAny<IReadOnlyDictionary<string, string>>(),
            It.Is<Dictionary<string, string>>(secrets => secrets["refreshToken"] == "rotated-refresh-token"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncDataAsync_WhenAPasswordIsSavedDuringTheRun_KeepsItAndDropsTheRotatedToken()
    {
        var fixture = new ServiceFixture(new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoReading });
        var saved = new Dictionary<string, string> { ["password"] = "new-password" };
        fixture.Secrets.Current = saved;

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        fixture.Secrets.Current.Should().BeSameAs(saved);
        fixture.TokenProvider.IsTokenExpired.Should().BeTrue("the next run signs in with what is stored");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("rotated-refresh-token")]
    public async Task SyncDataAsync_StoresTheUsernameBesideATokenStoredWithoutOne(string? returned)
    {
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler
            {
                MonitorDataJson = MonitorDataWithNoReading,
                TokenResponseJson = returned is null
                    ? """{"access_token":"new-access-token"}"""
                    : $$"""{"access_token":"new-access-token","refresh_token":"{{returned}}"}""",
            },
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", RefreshToken = "pasted" });
        fixture.Secrets.Current = new() { ["refreshToken"] = "pasted" };
        fixture.Secrets.ReadInto(fixture.Config);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        fixture.Secrets.Current.Should().Contain("refreshToken", returned ?? "pasted")
            .And.Contain("refreshTokenUsername", "user@example.com");
    }

    [Fact]
    public async Task SyncDataAsync_DoesNotUseASessionOfTheUsernameTheSettingsNamedBefore()
    {
        var handler = new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoReading };
        var fixture = new ServiceFixture(handler);
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        var renamed = fixture.Secrets.ReadInto(new CareLinkConnectorConfiguration
        {
            Username = "other@example.com",
            Server = "EU",
            RefreshToken = "rotated-refresh-token",
            RefreshTokenUsername = "user@example.com",
        });

        var result = await fixture.Service.SyncDataAsync(request, renamed, CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
        handler.Requests.Count(r => r.Url == CareLinkFakeHandler.TokenUrl).Should().Be(1);
        fixture.Secrets.Current.Should().Contain("refreshTokenUsername", "user@example.com");
    }

    private const string MonitorDataWithNoReading = """{"currentServerTime":1767261600000,"lastSG":{}}""";

    [Fact]
    public async Task SyncDataAsync_WhenTheSecretsStoreIsDownWhilePersistingARotatedRefreshToken_RunsOn()
    {
        var fixture = new ServiceFixture(new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoReading });
        fixture.ConfigService
            .Setup(s => s.SaveRuntimeSecretsAsync(
                "CareLink", It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConnectorStoreUnavailableException("The database is down.", new InvalidOperationException("save failed")));

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        await run.Should().NotThrowAsync();
        fixture.ConfigService.Verify(s => s.SaveRuntimeSecretsAsync(
            "CareLink",
            It.IsAny<IReadOnlyDictionary<string, string>>(),
            It.Is<Dictionary<string, string>>(secrets => secrets["refreshToken"] == "rotated-refresh-token"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncDataAsync_WhenPersistingARotatedRefreshTokenFailsWithADefect_Propagates()
    {
        var fixture = new ServiceFixture(new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoReading });
        fixture.ConfigService
            .Setup(s => s.SaveRuntimeSecretsAsync(
                "CareLink", It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Secret encryption is not configured."));

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>Leaves only the alarm step able to publish, so its failure cannot be confused for another step's.</summary>
    private static CareLinkConnectorConfiguration AlarmOnlyConfiguration() => new()
    {
        Username = "user@example.com",
        Server = "EU",
        SyncGlucose = false,
        SyncDeviceStatus = false,
        SyncBoluses = false,
        SyncCarbIntake = false,
        SyncTempBasals = false,
    };

    private const string MonitorDataWithTimeZone = """
        {
          "currentServerTime": 1767261600000,
          "clientTimeZoneName": "Australia/Sydney",
          "lastSG": {},
          "markers": []
        }
        """;

    [Fact]
    public async Task SyncDataAsync_WhenSeedingTheTimezoneTimelineTimesOut_RunsOn()
    {
        var timeline = new Mock<ITimezoneTimelineService>();
        timeline
            .Setup(t => t.EnsureOriginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The timeline store timed out."));
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithTimeZone },
            timezoneTimeline: timeline.Object);

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        await run.Should().NotThrowAsync();
        timeline.Verify(t => t.EnsureOriginAsync("Australia/Sydney", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheCallerCancelsWhileSeedingTheTimezoneTimeline_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var timeline = new Mock<ITimezoneTimelineService>();
        timeline
            .Setup(t => t.EnsureOriginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((_, token) =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(false);
            });
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithTimeZone },
            timezoneTimeline: timeline.Object);

        var run = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, cancellation.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        timeline.Verify(t => t.EnsureOriginAsync("Australia/Sydney", It.IsAny<CancellationToken>()), Times.Once);
    }

    private static string MonitorDataWithNoServerTime(string pumpTime) => $$"""
        {
          "sMedicalDeviceTime": "{{pumpTime}}",
          "pumpCommunicationState": false,
          "lastSG": { "sg": 120, "datetime": "{{pumpTime}}", "kind": "SG" },
          "sgs": [{ "sg": 120, "datetime": "{{pumpTime}}", "kind": "SG" }],
          "markers": [
            {
              "type": "INSULIN",
              "dateTime": "{{pumpTime}}",
              "id": 1,
              "bolusType": "NORMAL",
              "programmedFastAmount": 2.5,
              "deliveredFastAmount": 2.5
            }
          ],
          "lastAlarm": { "type": "PUMP_SUSPEND", "code": 816, "flash": true, "datetime": "{{pumpTime}}" },
          "notificationHistory": {
            "activeNotifications": [
              {
                "referenceGUID": "11111111-1111-1111-1111-111111111111",
                "triggeredDateTime": "{{pumpTime}}",
                "type": "ALERT",
                "faultId": 105,
                "messageId": "BC_SID_LOW_RESERVOIR"
              }
            ]
          }
        }
        """;

    private static CareLinkConnectorConfiguration AllTimedStepsConfiguration()
    {
        var config = GlucoseOnlyConfiguration();
        config.SyncDeviceStatus = true;
        config.SyncBoluses = true;
        config.SyncDeviceEvents = true;
        return config;
    }

    private static readonly SyncRequest AllTimedStepsRequest = new()
    {
        DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceStatus, SyncDataType.Boluses, SyncDataType.DeviceEvents],
    };

    private static TimezoneTimeline SydneyTimeline() =>
        new([new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = "Australia/Sydney" }]);

    private static Mock<ITimezoneTimelineService> TimelineService(TimezoneTimeline timeline)
    {
        var service = new Mock<ITimezoneTimelineService>();
        service
            .Setup(t => t.GetResolverAsync(It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(timeline);
        return service;
    }

    [Theory]
    [InlineData("2026-01-15T14:30:00", "2026-01-15T03:30:00Z")]
    [InlineData("2026-07-15T14:30:00", "2026-07-15T04:30:00Z")]
    public async Task SyncDataAsync_WithNoServerTime_PlacesRecordsByTheTenantZone(string pumpTime, string expectedUtc)
    {
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoServerTime(pumpTime) },
            AllTimedStepsConfiguration(), withPublisher: true,
            timezoneTimeline: TimelineService(SydneyTimeline()).Object);

        var result = await fixture.Service.SyncDataAsync(AllTimedStepsRequest, fixture.Config, CancellationToken.None);

        var expected = DateTime.Parse(
            expectedUtc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal);
        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle().Which.Timestamp.Should().Be(expected);
        fixture.PublishedBoluses.Should().ContainSingle().Which.Timestamp.Should().Be(expected);
        fixture.PublishedSystemEvents.Should().NotBeEmpty().And.OnlyContain(e => e.Mills == new DateTimeOffset(expected).ToUnixTimeMilliseconds());
        var status = fixture.PublishedDeviceStatuses.Should().ContainSingle().Subject;
        status.Mills.Should().Be(new DateTimeOffset(expected).ToUnixTimeMilliseconds());
        DateTimeOffset.Parse(status.Pump!.Clock!, System.Globalization.CultureInfo.InvariantCulture)
            .ToUnixTimeMilliseconds().Should().Be(status.Mills);
    }

    [Fact]
    public async Task SyncDataAsync_WithNoServerTimeAndNoTimeline_ReadsTheProfileZone()
    {
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings
            .Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Australia/Sydney");
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoServerTime("2026-07-15T14:30:00") },
            GlucoseOnlyConfiguration(), withPublisher: true,
            timezoneTimeline: TimelineService(new TimezoneTimeline([])).Object,
            therapySettings: therapySettings.Object);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle()
            .Which.Timestamp.Should().Be(new DateTime(2026, 7, 15, 4, 30, 0, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncDataAsync_WithNoServerTimeAndNoTenantZone_FailsTheRunStoringNothingAndWarnsOnce(
        bool withTimelineService)
    {
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoServerTime("2026-07-15T14:30:00") },
            AllTimedStepsConfiguration(), withPublisher: true, logger: logger,
            timezoneTimeline: withTimelineService ? TimelineService(new TimezoneTimeline([])).Object : null);

        var result = await fixture.Service.SyncDataAsync(AllTimedStepsRequest, fixture.Config, CancellationToken.None);

        AssertNothingStored(fixture);
        result.Success.Should().BeFalse("a sync that stored none of the timed records is not a healthy one");
        result.Errors.Should().ContainSingle().Which.Should().Contain("tenant has no time zone");
        logger.Warnings.Should().ContainSingle(w => w.Contains("tenant has no time zone"));
    }

    [Fact]
    public async Task SyncDataAsync_WithNoServerTimeAndATimelineReadThatFails_CountsAsNoZone()
    {
        var timeline = new Mock<ITimezoneTimelineService>();
        timeline
            .Setup(t => t.GetResolverAsync(It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The timeline is unreadable."));
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoServerTime("2026-07-15T14:30:00") },
            AllTimedStepsConfiguration(), withPublisher: true, logger: logger, timezoneTimeline: timeline.Object);

        var result = await fixture.Service.SyncDataAsync(AllTimedStepsRequest, fixture.Config, CancellationToken.None);

        AssertNothingStored(fixture);
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("the tenant's time zone could not be read");
        logger.Warnings.Should().Contain(w => w.Contains("Failed to read the tenant time zone"));
    }

    [Fact]
    public async Task SyncDataAsync_WithNoServerTimeAndAnUnreadablePumpTime_NamesThePumpTimeAsTheCause()
    {
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoServerTime("not a time") },
            AllTimedStepsConfiguration(), withPublisher: true, logger: logger,
            timezoneTimeline: TimelineService(SydneyTimeline()).Object);

        var result = await fixture.Service.SyncDataAsync(AllTimedStepsRequest, fixture.Config, CancellationToken.None);

        AssertNothingStored(fixture);
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("pump time does not read");
        logger.Warnings.Should().ContainSingle(w => w.Contains("pump time does not read"));
    }

    private static string MonitorDataWithNoPumpTime(string? pumpTime) =>
        MonitorDataWithNoServerTime("2026-07-15T14:30:00").Replace(
            "\"sMedicalDeviceTime\": \"2026-07-15T14:30:00\",",
            $"\"currentServerTime\": {ServerTimeOfTempBasals}," + (pumpTime is null ? "" : $"\"sMedicalDeviceTime\": \"{pumpTime}\","),
            StringComparison.Ordinal);

    [Theory]
    [InlineData(null)]
    [InlineData("not a time")]
    public async Task SyncDataAsync_WithAnUnreadablePumpTime_PlacesRecordsByTheTenantZone(string? pumpTime)
    {
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoPumpTime(pumpTime) },
            AllTimedStepsConfiguration(), withPublisher: true,
            timezoneTimeline: TimelineService(SydneyTimeline()).Object);

        var result = await fixture.Service.SyncDataAsync(AllTimedStepsRequest, fixture.Config, CancellationToken.None);

        var expected = new DateTime(2026, 7, 15, 4, 30, 0, DateTimeKind.Utc);
        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle().Which.Timestamp.Should().Be(expected);
        fixture.PublishedBoluses.Should().ContainSingle().Which.Timestamp.Should().Be(expected);
        fixture.PublishedSystemEvents.Should().NotBeEmpty().And.OnlyContain(e => e.Mills == new DateTimeOffset(expected).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task SyncDataAsync_WithAnUnreadablePumpTimeAndNoTenantZone_FailsTheRunStoringNothingAndWarnsOnce()
    {
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithNoPumpTime("not a time") },
            AllTimedStepsConfiguration(), withPublisher: true, logger: logger);

        var result = await fixture.Service.SyncDataAsync(AllTimedStepsRequest, fixture.Config, CancellationToken.None);

        AssertNothingStored(fixture);
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should()
            .Contain("no pump time that reads").And.Contain("tenant has no time zone");
        logger.Warnings.Should().ContainSingle().Which.Should().NotContain("not a time");
    }

    private static string MonitorDataWithTempBasals(string? serverTime, string? pumpTime = "2026-07-15T14:30:00") => $$"""
        {
          {{(serverTime is null ? "" : $"\"currentServerTime\": {serverTime},")}}
          "sMedicalDeviceTime": "{{pumpTime}}",
          "lastSG": { "sg": 120, "datetime": "2026-07-15T14:30:00", "kind": "SG" },
          "markers": [
            { "type": "AUTO_BASAL_DELIVERY", "dateTime": "2026-07-15T14:20:00", "id": 1, "bolusAmount": 0.1 },
            { "type": "AUTO_BASAL_DELIVERY", "dateTime": "2026-07-15T14:25:00", "id": 2, "bolusAmount": 0.2 }
          ]
        }
        """;

    private static readonly string ServerTimeOfTempBasals =
        new DateTimeOffset(2026, 7, 15, 4, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A zero is how some payloads say that they have no server time.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    public async Task SyncDataAsync_WithNoServerTime_DeletesNoTempBasalAndWarnsOnce(string? serverTime)
    {
        var (fixture, logger) = await SyncTempBasalsAsync(serverTime);

        fixture.PublishedTempBasals.Should().HaveCount(2);
        fixture.TempBasalReconciles.Should().Equal(false);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("has no server time")
            .And.NotContain("Sydney").And.NotContain("2026-07-15");
    }

    [Fact]
    public async Task SyncDataAsync_WithAnUnreadablePumpTime_DeletesNoTempBasalAndWarnsOnce()
    {
        var (fixture, logger) = await SyncTempBasalsAsync(ServerTimeOfTempBasals, pumpTime: "not a time");

        fixture.PublishedTempBasals.Should().HaveCount(2);
        fixture.TempBasalReconciles.Should().Equal(false);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("has no pump time that reads")
            .And.NotContain("Sydney").And.NotContain("not a time");
    }

    [Fact]
    public async Task SyncDataAsync_WithServerTime_ReconcilesTempBasalsAndWarnsOfNothing()
    {
        var (fixture, logger) = await SyncTempBasalsAsync(ServerTimeOfTempBasals);

        fixture.PublishedTempBasals.Should().HaveCount(2);
        fixture.TempBasalReconciles.Should().Equal(true);
        logger.Warnings.Should().BeEmpty();
    }

    /// <summary>A publish named by the connector would skip the move of the stored rows.</summary>
    [Fact]
    public async Task SyncDataAsync_WithNoServerTime_ARecorrectionStillMovesTheStoredTempBasals()
    {
        var (fixture, _) = await SyncTempBasalsAsync(
            null, SyncRequest.Recorrection(new DateTime(2026, 7, 15, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 7, 16, 0, 0, 0, DateTimeKind.Utc)));

        fixture.RedatedTempBasals.Should().HaveCount(2);
        fixture.TempBasalReconciles.Should().Equal(false);
    }

    private static async Task<(ServiceFixture Fixture, ListLogger<CareLinkConnectorService> Logger)> SyncTempBasalsAsync(
        string? serverTime, SyncRequest? request = null, string? pumpTime = "2026-07-15T14:30:00")
    {
        var config = GlucoseOnlyConfiguration();
        config.SyncTempBasals = true;
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler { MonitorDataJson = MonitorDataWithTempBasals(serverTime, pumpTime) },
            config, withPublisher: true, logger: logger,
            timezoneTimeline: TimelineService(SydneyTimeline()).Object);

        var result = await fixture.Service.SyncDataAsync(
            request ?? new SyncRequest { DataTypes = [SyncDataType.TempBasals] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        return (fixture, logger);
    }

    private static void AssertNothingStored(ServiceFixture fixture)
    {
        fixture.PublishedGlucose.Should().BeEmpty();
        fixture.PublishedDeviceStatuses.Should().BeEmpty();
        fixture.PublishedBoluses.Should().BeEmpty();
        fixture.PublishedSystemEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_WithServerTime_LogsTheRoundingResidualAndPumpCommunicationState()
    {
        var logger = new ListLogger<CareLinkConnectorService>();
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler
            {
                MonitorDataJson = """
                    {
                      "currentServerTime": 1767261600000,
                      "sMedicalDeviceTime": "2026-01-01T20:09:00",
                      "pumpCommunicationState": false,
                      "lastSG": { "sg": 120, "datetime": "2026-01-01T20:00:00", "kind": "SG" }
                    }
                    """
            },
            GlucoseOnlyConfiguration(), withPublisher: true, logger: logger);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        var entries = logger.Entries.Zip(logger.Properties)
            .Where(e => e.First.Level == LogLevel.Debug && e.Second.ContainsKey("ResidualMinutes"))
            .ToList();
        entries.Should().ContainSingle();
        entries[0].Second["OffsetMinutes"].Should().Be(615.0);
        entries[0].Second["ResidualMinutes"].Should().Be(-6.0);
        entries[0].Second["PumpCommunicationState"].Should().Be(false);
    }

    /// <summary>Wires the connector service and a real token provider onto one fake handler.</summary>
    private sealed class ServiceFixture
    {
        internal CareLinkConnectorService Service { get; }
        internal CareLinkAuthTokenProvider TokenProvider { get; }
        internal CareLinkConnectorConfiguration Config { get; }
        internal Mock<IConnectorConfigurationService> ConfigService { get; } = new();
        internal ConnectorSecretStore Secrets { get; }
        internal List<SensorGlucose> PublishedGlucose { get; } = [];
        internal List<Nocturne.Core.Models.DeviceStatus> PublishedDeviceStatuses { get; } = [];
        internal List<Bolus> PublishedBoluses { get; } = [];
        internal List<SystemEvent> PublishedSystemEvents { get; } = [];
        internal bool SystemEventsLand { get; init; } = true;
        internal SyncDataType? PublishThrowsFor { get; init; }
        internal List<TempBasal> PublishedTempBasals { get; } = [];
        internal List<TempBasal> RedatedTempBasals { get; } = [];

        /// <summary>Whether each publish of temp basals deletes the stored ones its batch lacks.</summary>
        internal List<bool> TempBasalReconciles { get; } = [];

        internal ServiceFixture(
            CareLinkFakeHandler handler,
            CareLinkConnectorConfiguration? config = null,
            bool withPublisher = false,
            ITimezoneTimelineService? timezoneTimeline = null,
            IConnectorPublisher? store = null,
            ILogger<CareLinkConnectorService>? logger = null,
            ITherapySettingsResolver? therapySettings = null,
            HttpMessageHandler? serviceHandler = null,
            Dictionary<string, string>? secrets = null,
            TimeProvider? timeProvider = null,
            IPatientRecordRepository? patientRecords = null)
        {
            Config = config ?? new CareLinkConnectorConfiguration
            {
                Username = "user@example.com",
                Server = "EU",
            };

            Secrets = new ConnectorSecretStore(
                secrets ?? new() { ["refresh_token"] = "stored-refresh-token" }, ConfigService);
            Secrets.ReadInto(Config);

            var serverResolver = new ConnectorServerResolver<CareLinkConnectorConfiguration>(
                null, null, CareLinkConstants.Servers.Eu);

            TokenProvider = new HandlerBackedTokenProvider(
                new HttpClient(handler),
                new ConnectorTokenCache(TimeProvider.System),
                serverResolver,
                ResolvedTenant.Accessor(),
                NullLogger<CareLinkAuthTokenProvider>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                handler);

            var publisher = store;
            if (withPublisher)
            {
                var glucose = new Mock<IGlucosePublisher>();
                glucose
                    .Setup(p => p.PublishSensorGlucoseAsync(
                        It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => Publish(SyncDataType.Glucose, PublishedGlucose, batch))
                    .ReturnsAsync(true);

                var device = new Mock<IDevicePublisher>();
                device
                    .Setup(p => p.PublishDeviceStatusAsync(
                        It.IsAny<IEnumerable<Nocturne.Core.Models.DeviceStatus>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<Nocturne.Core.Models.DeviceStatus>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => Publish(SyncDataType.DeviceStatus, PublishedDeviceStatuses, batch))
                    .ReturnsAsync(true);

                var treatments = new Mock<ITreatmentPublisher>();
                treatments
                    .Setup(p => p.PublishBolusesAsync(
                        It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<Bolus>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => Publish(SyncDataType.Boluses, PublishedBoluses, batch))
                    .ReturnsAsync(true);
                treatments
                    .Setup(p => p.RedateTempBasalsAsync(
                        It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>(),
                        It.IsAny<IReadOnlyDictionary<string, DateTime>?>()))
                    .Callback<IEnumerable<TempBasal>, string, CancellationToken, IReadOnlySet<string>?, IReadOnlyDictionary<string, DateTime>?>(
                        (batch, _, _, _, _) => RedatedTempBasals.AddRange(batch))
                    .ReturnsAsync(true);
                treatments
                    .Setup(p => p.PublishTempBasalsAsync(
                        It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                        It.IsAny<IReadOnlySet<string>?>(), It.IsAny<bool>(), It.IsAny<Func<string, SourcePosition?>?>(),
                        It.IsAny<bool>()))
                    .Callback<IEnumerable<TempBasal>, string, WriteOrigin, CancellationToken,
                        IReadOnlySet<string>?, bool, Func<string, SourcePosition?>?, bool>(
                        (batch, _, _, _, _, reconcile, _, _) =>
                        {
                            PublishedTempBasals.AddRange(batch);
                            TempBasalReconciles.Add(reconcile);
                        })
                    .ReturnsAsync(true);

                var metadata = new Mock<IMetadataPublisher>();
                metadata
                    .Setup(p => p.PublishSystemEventsAsync(
                        It.IsAny<IEnumerable<SystemEvent>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<SystemEvent>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => PublishedSystemEvents.AddRange(batch))
                    .ReturnsAsync(() => SystemEventsLand);

                var mock = new Mock<IConnectorPublisher>();
                mock.Setup(p => p.IsAvailable).Returns(true);
                mock.Setup(p => p.Glucose).Returns(glucose.Object);
                mock.Setup(p => p.Device).Returns(device.Object);
                mock.Setup(p => p.Treatments).Returns(treatments.Object);
                mock.Setup(p => p.Metadata).Returns(metadata.Object);
                publisher = mock.Object;
            }

            Service = new CareLinkConnectorService(
                new HttpClient(serviceHandler ?? handler),
                serverResolver,
                TokenProvider,
                ConfigService.Object,
                logger ?? NullLogger<CareLinkConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                timeProvider ?? TimeProvider.System,
                publisher,
                timezoneTimeline,
                therapySettings: therapySettings,
                patientRecords: patientRecords);
        }

        private void Publish<T>(SyncDataType type, List<T> published, IEnumerable<T> batch)
        {
            if (PublishThrowsFor == type)
                throw new InvalidOperationException("The publish failed.");

            published.AddRange(batch);
        }
    }

    private sealed class HandlerBackedTokenProvider(
        HttpClient httpClient,
        IConnectorTokenCache tokenCache,
        IConnectorServerResolver<CareLinkConnectorConfiguration> serverResolver,
        ITenantAccessor tenantAccessor,
        ILogger<CareLinkAuthTokenProvider> logger,
        IRetryDelayStrategy retryDelayStrategy,
        HttpMessageHandler handler)
        : CareLinkAuthTokenProvider(httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy, TimeProvider.System)
    {
        protected override CareLinkAuthFlowService CreateAuthFlow() => new(NullLogger.Instance, handler);
    }
}
