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
        result.Reason.Should().Be(ConnectorSyncReason.PatientNotChosen);
        logger.Errors.Should().Contain(message => message.Contains("the 2 linked"));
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
        result.Reason.Should().Be(ConnectorSyncReason.PatientNotChosen);
        fixture.PublishedGlucose.Should().BeEmpty();
        service.CallsTo(PeriodicEndpoint).Should().Be(0);
    }

    /// <summary>The monitor and connect endpoints name no patient, so a care partner's run asks neither.</summary>
    [Theory]
    [InlineData("CARE_PARTNER", "patient-2")]
    [InlineData("CARE_PARTNER_OUS", "patient-2")]
    [InlineData(" care_partner_other", "patient-2")]
    [InlineData("CARE_PARTNER", null)]
    public async Task SyncDataAsync_ForACarePartner_ReadsOnlyWhatNamesThePatient(string role, string? patientId)
    {
        var service = Account(role)
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Json("""[{ "username": "patient-2" }]"""))
            .On("/patient/monitor/data", _ => FakeHttpHandler.Json(OneReading))
            .On("/patient/connect/data", _ => FakeHttpHandler.Json(OneReading));

        var (fixture, result) = await SyncGlucoseAsync(service, patientId: patientId);

        fixture.PublishedGlucose.Should().BeEmpty();
        result.Success.Should().BeFalse();
        service.CallsTo("/patient/monitor/data").Should().Be(0);
        service.CallsTo("/patient/connect/data").Should().Be(0);
        BodyOf(service, "/v6/display/data")["patientId"].Should().Be("patient-2");
    }

    [Fact]
    public async Task SyncDataAsync_ForACarePartnerOfOnePatientWithNoneSet_StoresTheirReadings()
    {
        var service = WithPeriodicData(Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Json("""[{ "username": "patient-1" }]""")));

        var (fixture, result) = await SyncGlucoseAsync(service);

        result.Success.Should().BeTrue();
        fixture.PublishedGlucose.Should().ContainSingle();
        BodyOf(service, "https://periodic.example/data")["patientId"].Should().Be("patient-1");
    }

    /// <summary>Only the role tells whose data the endpoints that name no patient answer with.</summary>
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", ConnectorSyncReason.SourceUnavailable)]
    [InlineData(HttpStatusCode.OK, "{}", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(HttpStatusCode.OK, "{ \"role\": \"CLINICIAN\" }", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(HttpStatusCode.OK, "null", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(HttpStatusCode.OK, "{ \"role\": null }", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(HttpStatusCode.OK, "<html>", ConnectorSyncReason.AnswerUnreadable)]
    public async Task SyncDataAsync_WhenTheRoleIsUnknown_StoresNothingAndFails(
        HttpStatusCode status, string body, ConnectorSyncReason expected)
    {
        var service = WithPeriodicData(new FakeHttpHandler()
            .On("/patient/users/me", _ => FakeHttpHandler.Status(status, body))
            .On("/patient/monitor/data", _ => FakeHttpHandler.Json(OneReading)));

        var (fixture, result) = await SyncGlucoseAsync(service, patientId: "patient-2");

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(expected);
        fixture.PublishedGlucose.Should().BeEmpty();
        service.Requests.Should().ContainSingle();
    }

    /// <summary>The stored refresh token outlives a change of username, and would go on reading the old account.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("entered-refresh-token")]
    public async Task SyncDataAsync_AfterTheUsernameChanged_DoesNotUseTheRefreshTokenOfTheOldOne(string? entered)
    {
        var handler = new CareLinkFakeHandler { MonitorDataJson = OneReading };
        var fixture = new ServiceFixture(handler, withPublisher: true,
            config: new CareLinkConnectorConfiguration
            {
                Username = "user@example.com", Server = "EU", RefreshToken = entered,
            },
            secrets: entered is null ? null : new() { ["refreshToken"] = entered });
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        fixture.PublishedGlucose.Should().ContainSingle("a token stored with no username is used, and stored with it");

        var changed = LoadedFor("other@example.com", fixture.Secrets);
        var result = await fixture.Service.SyncDataAsync(request, changed, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
        fixture.PublishedGlucose.Should().ContainSingle();
        handler.Requests.Count(r => r.Url == CareLinkFakeHandler.TokenUrl).Should().Be(1);
    }

    /// <summary>A token entered together with the new username is that account's.</summary>
    [Fact]
    public async Task SyncDataAsync_AfterTheUsernameChanged_UsesANewlyEnteredRefreshToken()
    {
        var handler = new CareLinkFakeHandler { MonitorDataJson = OneReading };
        var fixture = new ServiceFixture(handler, withPublisher: true);
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        fixture.Secrets.Current = new() { ["refreshToken"] = "entered-refresh-token" };
        var changed = LoadedFor("other@example.com", fixture.Secrets);
        var result = await fixture.Service.SyncDataAsync(request, changed, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        handler.Requests.Last(r => r.Url == CareLinkFakeHandler.TokenUrl).Body.Should().Contain("entered-refresh-token");
    }

    /// <summary>The settings of the next run: the username set now, over the secrets that are stored now.</summary>
    private static CareLinkConnectorConfiguration LoadedFor(string username, ConnectorSecretStore secrets) =>
        secrets.ReadInto(new CareLinkConnectorConfiguration
        {
            Username = username,
            Server = "EU",
            RefreshToken = secrets.Current!.GetValueOrDefault("refreshToken"),
            RefreshTokenUsername = secrets.Current!.GetValueOrDefault("refreshTokenUsername"),
        });

    /// <summary>CareLink may refuse a patient who is no longer linked, or answer with no readings.</summary>
    [Theory]
    [InlineData("""[{ "username": "patient-1" }]""", null, ConnectorSyncReason.PatientNotFound)]
    [InlineData("[]", null, ConnectorSyncReason.PatientNotFound)]
    [InlineData("""[{ "username": "patient-1" }]""", "{}", ConnectorSyncReason.PatientNotFound)]
    [InlineData("""[{ "username": "Patient-2" }]""", null, ConnectorSyncReason.AccessRefused)]
    [InlineData(null, null, ConnectorSyncReason.AccessRefused)]
    public async Task SyncDataAsync_ForACarePartnerWhoseSetPatientGivesNoReadings_SaysWhetherThePatientIsLinked(
        string? linked, string? answer, ConnectorSyncReason expected)
    {
        var service = Account("CARE_PARTNER").On("/display/data", _ => answer is null
            ? FakeHttpHandler.Status(HttpStatusCode.Forbidden)
            : FakeHttpHandler.Json(answer));
        if (linked is not null)
            service.On("/patient/m2m/links/patients", _ => FakeHttpHandler.Json(linked));

        var (_, result) = await SyncGlucoseAsync(service, patientId: "patient-2");

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(expected);
    }

    /// <summary>
    /// The account no longer follows the person that is set. Whatever the data endpoints would answer, nothing is
    /// asked for and nothing is stored.
    /// </summary>
    [Theory]
    [InlineData("""[{ "username": "patient-1" }]""")]
    [InlineData("[]")]
    public async Task SyncDataAsync_WhenTheSetPatientIsNotLinked_StoresNothingAndForgetsNobody(string linked)
    {
        var service = WithPeriodicData(Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Json(linked)));
        var store = new InMemoryConnectorStateStore();
        var kept = JsonSerializer.SerializeToNode(new FollowedPerson(new ListedPerson("patient-1", "patient-1"), null))!;
        store.Vendor[FollowedPerson.VendorStateKey] = kept;
        var publisher = new StoringConnectorPublisher(store);
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler(),
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", PatientId = "patient-2" },
            store: publisher, serviceHandler: service);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.PatientNotFound);
        publisher.Stored.Should().BeEmpty();
        service.CallsTo(PeriodicEndpoint).Should().Be(0);
        store.Vendor[FollowedPerson.VendorStateKey]!.ToJsonString().Should().Be(kept.ToJsonString());
    }

    /// <summary>Each request for data names the person, so a list that CareLink does not give makes no gap.</summary>
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.Forbidden, "")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, "null")]
    [InlineData(HttpStatusCode.OK, """[{ "firstName": "A" }]""")]
    public async Task SyncDataAsync_WhenTheLinkedPatientsCannotBeRead_StoresTheReadingsOfTheSetPatient(
        HttpStatusCode status, string body)
    {
        var service = WithPeriodicData(Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Status(status, body)));

        var (fixture, result) = await SyncGlucoseAsync(service, patientId: "patient-2");

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        fixture.PublishedGlucose.Should().ContainSingle();
        BodyOf(service, PeriodicEndpoint)["patientId"].Should().Be("patient-2");
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheListAndTheDataFail_NamesTheCauseOfTheData()
    {
        var service = Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable))
            .On("/display/data", _ => FakeHttpHandler.Status(HttpStatusCode.Forbidden));

        var (_, result) = await SyncGlucoseAsync(service, patientId: "patient-2");

        result.Reason.Should().Be(ConnectorSyncReason.AccessRefused);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    public async Task SyncDataAsync_ForACarePartnerOfAPatientWithAGuardian_AsksTheAddressThatNamesThePatient(string? pumpAnswer)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var service = Account("CARE_PARTNER")
            .On("/patient/m2m/connect/data/gc/patients/", _ => FakeHttpHandler.Json(OneReading));
        if (pumpAnswer is not null)
            service.On("/display/data", _ => FakeHttpHandler.Json(pumpAnswer));
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler(),
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", PatientId = "patient/2" },
            withPublisher: true, serviceHandler: service, timeProvider: new FakeTimeProvider(now));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        fixture.PublishedGlucose.Should().ContainSingle();
        service.Requests[^1].Uri!.AbsoluteUri.Should().Be(
            "https://carelink.minimed.eu/patient/m2m/connect/data/gc/patients/patient%2F2"
            + $"?cpSerialNumber=NONE&msgType=last24hours&requestTime={now.ToUnixTimeMilliseconds()}");
    }

    [Fact]
    public async Task SyncDataAsync_WhenThePumpOfThePatientGivesReadings_DoesNotAskTheGuardianAddress()
    {
        var service = WithPeriodicData(Account("CARE_PARTNER"));

        await SyncGlucoseAsync(service, patientId: "patient-2");

        service.CallsTo("/gc/patients/").Should().Be(0);
    }

    /// <summary>The account was read with the same token, so its refusal at an address of a care partner costs no sign-in.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheListAndTheGuardianAddressRefuseTheToken_KeepsIt()
    {
        var service = Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Status(HttpStatusCode.Unauthorized))
            .On("/display/data", _ => FakeHttpHandler.Json("{}"))
            .On("/gc/patients/", _ => FakeHttpHandler.Status(HttpStatusCode.Unauthorized));

        var (fixture, _) = await SyncGlucoseAsync(service, patientId: "patient-2");

        service.CallsTo("/gc/patients/").Should().Be(1);
        (await fixture.TokenProvider.GetCachedSessionAsync()).Should().NotBeNull();
    }

    /// <summary>An answer without readings says nothing of the pump's data, which could not be read.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenThePumpEndpointsFailAndTheGuardianAddressHasNoReadings_Fails()
    {
        var service = Account("CARE_PARTNER")
            .On("/display/data", _ => FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable))
            .On("/gc/patients/", _ => FakeHttpHandler.Json("{}"));

        var (_, result) = await SyncGlucoseAsync(service, patientId: "patient-2");

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
    }

    [Theory]
    [InlineData(null, ConnectorSyncReason.OtherPersonListed)]
    [InlineData("patient-1", ConnectorSyncReason.AccessRefused)]
    public async Task SyncDataAsync_WhenACarePartnerIsLinkedToAnotherPatient_AsksForNoDataUnlessTheSettingsNameThem(
        string? patientId, ConnectorSyncReason expected)
    {
        var service = Account("CARE_PARTNER")
            .On("/patient/m2m/links/patients", _ => FakeHttpHandler.Json("""[{ "username": "patient-1" }]"""))
            .On("/display/data", _ => FakeHttpHandler.Status(HttpStatusCode.Forbidden));
        var store = new InMemoryConnectorStateStore();
        store.Vendor[FollowedPerson.VendorStateKey] =
            JsonSerializer.SerializeToNode(new FollowedPerson(new ListedPerson("patient-0", "patient-0"), null))!;
        var fixture = new ServiceFixture(
            new CareLinkFakeHandler(),
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", PatientId = patientId },
            store: new StoringConnectorPublisher(store), serviceHandler: service);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Reason.Should().Be(expected);
        service.Requests.Any(r => r.Url.Contains("/display/data")).Should().Be(patientId is not null);
    }

    [Theory]
    [InlineData("patient-2", false)]
    [InlineData("own-id", true)]
    [InlineData("4711", true)]
    [InlineData(" Own-Name ", true)]
    [InlineData("user@example.com", false)]
    [InlineData(" ", true)]
    public async Task SyncDataAsync_ForAPatientsOwnAccount_StoresOnlyWhenTheSetPatientIsThem(string patientId, bool stores)
    {
        var service = new FakeHttpHandler()
            .On("/patient/users/me", _ => FakeHttpHandler.Json(
                """{ "id": "own-id", "accountId": 4711, "username": "own-name", "role": "PATIENT_OUS" }"""))
            .On("/patient/monitor/data", _ => FakeHttpHandler.Json(OneReading));

        var (fixture, result) = await SyncGlucoseAsync(service, patientId: patientId);

        result.Success.Should().Be(stores);
        fixture.PublishedGlucose.Should().HaveCount(stores ? 1 : 0);
        if (!stores)
            result.Reason.Should().Be(ConnectorSyncReason.PatientNotFound);
    }
}
