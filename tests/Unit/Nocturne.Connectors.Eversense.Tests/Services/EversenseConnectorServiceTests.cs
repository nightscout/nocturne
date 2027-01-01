using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Eversense.Configurations;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Connectors.Eversense.Models;
using Nocturne.Connectors.Eversense.Services;
using Xunit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.Eversense.Tests.Services;

public class EversenseConnectorServiceTests
{
    #region SyncDataAsync (PerformSyncInternalAsync) Tests

    [Fact]
    public async Task SyncDataAsync_SinglePatientWithValidGlucose_PublishesSensorGlucose()
    {
        // Arrange
        var patients = new List<EversensePatientDatum>
        {
            new()
            {
                UserName = "patient@example.com",
                CurrentGlucose = 120,
                GlucoseTrend = 3, // Flat
                CgTime = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"),
                IsTransmitterConnected = true
            }
        };

        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);
        publisherMock.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());
        publisherMock.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(),
                It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var fixture = new ServiceFixture(
            tokenToReturn: "valid-token",
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients)
            },
            publisher: publisherMock.Object);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().ContainKey(SyncDataType.Glucose).WhoseValue.Should().Be(1);

        publisherMock.Verify(p => p.Glucose.PublishSensorGlucoseAsync(
            It.Is<IEnumerable<SensorGlucose>>(sg => sg.Count() == 1),
            It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A null in the patient list is one malformed record. It is dropped before the list is read, so
    /// the patient beside it still syncs rather than the run failing on every cycle.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_NullEntryInThePatientList_SyncsThePatientBesideIt()
    {
        var patients = new List<EversensePatientDatum?>
        {
            null,
            new()
            {
                UserName = "patient@example.com",
                CurrentGlucose = 120,
                GlucoseTrend = 3,
                CgTime = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"),
                IsTransmitterConnected = true
            }
        };

        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);
        publisherMock.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());
        publisherMock.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(),
                It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients)
            },
            publisher: publisherMock.Object);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        result.ItemsSynced.Should().ContainKey(SyncDataType.Glucose).WhoseValue.Should().Be(1);
    }

    [Fact]
    public async Task SyncDataAsync_TransmitterDisconnected_StillPublishesLatestReading()
    {
        // Arrange
        var patients = new List<EversensePatientDatum>
        {
            new()
            {
                UserName = "patient@example.com",
                CurrentGlucose = 120,
                GlucoseTrend = 3,
                CgTime = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"),
                IsTransmitterConnected = false
            }
        };

        var publisherMock = CreatePublisher();

        var fixture = new ServiceFixture(
            tokenToReturn: "valid-token",
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients)
            },
            publisher: publisherMock.Object);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert — the connection flag lags the reading, so a fresh CGTime is published anyway.
        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().ContainKey(SyncDataType.Glucose).WhoseValue.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wearer@example.com")]
    public async Task SyncDataAsync_EmptyPatientList_ReportsUnhealthyWithGuidance(string? patientUsername)
    {
        // Arrange
        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);
        publisherMock.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());

        var fixture = new ServiceFixture(
            tokenToReturn: "valid-token",
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(new List<EversensePatientDatum>())
            },
            publisher: publisherMock.Object,
            patientUsername: patientUsername);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert — empty follow list is a setup problem, surfaced as unhealthy with instructions
        // rather than a silent successful empty sync.
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.Should().Contain("not following anyone");
        result.Reason.Should().Be(ConnectorSyncReason.EversenseFollowsNobody);

        publisherMock.Verify(p => p.Glucose.PublishSensorGlucoseAsync(
            It.IsAny<IEnumerable<SensorGlucose>>(),
            It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, ConnectorSyncReason.FetchFailed)]
    [InlineData(HttpStatusCode.Forbidden, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ConnectorSyncReason.SourceUnavailable)]
    public async Task SyncDataAsync_PatientListUnreachable_ReportsFailureWithoutCredentialWording(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        // Arrange — the API call fails at the transport layer, not as a refused credential, so the
        // error must not send the tenant to re-enter a working password.
        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);
        publisherMock.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());

        var fixture = new ServiceFixture(
            tokenToReturn: "valid-token",
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] =
                    new HttpResponseMessage(status)
            },
            publisher: publisherMock.Object);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.Should().NotContain("password").And.NotContain("email");
        result.Reason.Should().Be(expected);
    }

    /// <summary>The configured person stopped sharing, and one other person is still followed.</summary>
    [Fact]
    public async Task SyncDataAsync_TheConfiguredPersonIsGone_StoresNothingOfTheOneLeft()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(new List<EversensePatientDatum>
                {
                    CreateFollowedPatient(userId: 42, glucose: 125, cgTime: DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O")),
                }),
            },
            publisher: store,
            patientUsername: "gone@example.com");

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.PatientNotFound);
        store.Stored.Should().BeEmpty();
        fixture.RequestedUris.Should().NotContain(
            uri => uri.AbsolutePath.Contains(EversenseConstants.Endpoints.GetFollowingUserSensorGlucose, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null, ConnectorSyncReason.EversenseFollowsSeveral)]
    [InlineData("  ", ConnectorSyncReason.EversenseFollowsSeveral)]
    [InlineData("someone-else@example.com", ConnectorSyncReason.PatientNotFound)]
    public async Task SyncDataAsync_MultiplePatientsWithNoneNamed_ReportsUnhealthyAndNamesNobody(
        string? patientUsername, ConnectorSyncReason expected)
    {
        // Arrange
        var patients = new List<EversensePatientDatum>
        {
            new()
            {
                UserName = "alice@example.com",
                CurrentGlucose = 120,
                GlucoseTrend = 3,
                CgTime = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"),
                IsTransmitterConnected = true
            },
            new()
            {
                UserName = "bob@example.com",
                CurrentGlucose = 130,
                GlucoseTrend = 4,
                CgTime = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"),
                IsTransmitterConnected = true
            }
        };

        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);
        publisherMock.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());

        var fixture = new ServiceFixture(
            tokenToReturn: "valid-token",
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients)
            },
            publisher: publisherMock.Object,
            patientUsername: patientUsername);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert — ambiguous selection is surfaced as unhealthy, with the number of people and no name
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.Should().Contain("follows (2)").And.NotContain("alice@example.com").And.NotContain("bob@example.com");
        result.Reason.Should().Be(expected);

        publisherMock.Verify(p => p.Glucose.PublishSensorGlucoseAsync(
            It.IsAny<IEnumerable<SensorGlucose>>(),
            It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The person who is set can stop sharing and leave one other person in the list.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SyncDataAsync_TheSetPersonIsNotListed_StoresNothingAndSaysSo(int others)
    {
        var patients = Enumerable.Range(1, others)
            .Select(i => CreateFollowedPatient(
                userId: i, glucose: 125, cgTime: DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"),
                userName: $"other-{i}@example.com"))
            .ToList();
        List<SensorGlucose> published = [];
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients)
            },
            publisher: CreatePublisher(records => published.AddRange(records)).Object,
            patientUsername: "wearer@example.com");

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        published.Should().BeEmpty();
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.PatientNotFound);
        fixture.RequestedUris.Should().ContainSingle("no history is asked for");
    }

    [Fact]
    public async Task SyncDataAsync_TwoPeopleHaveTheSetUsername_StoresNothing()
    {
        var cgTime = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O");
        List<SensorGlucose> published = [];
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(new List<EversensePatientDatum>
                {
                    CreateFollowedPatient(userId: 1, glucose: 125, cgTime: cgTime),
                    CreateFollowedPatient(userId: 2, glucose: 90, cgTime: cgTime),
                })
            },
            publisher: CreatePublisher(records => published.AddRange(records)).Object,
            patientUsername: "patient@example.com");

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        published.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData(" Wearer@Example.com ")]
    public async Task SyncDataAsync_TheOnlyPersonIsNotSetOrIsTheSetOne_StoresTheirReadings(string? patientUsername)
    {
        List<SensorGlucose> published = [];
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(new List<EversensePatientDatum>
                {
                    CreateFollowedPatient(
                        userId: 0, glucose: 125, cgTime: DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"),
                        userName: "wearer@example.com")
                })
            },
            publisher: CreatePublisher(records => published.AddRange(records)).Object,
            patientUsername: patientUsername);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        published.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_WithHistory_PublishesHistoryAndLatestReading()
    {
        // Arrange
        var latestTime = new DateTime(2026, 10, 16, 10, 10, 0, DateTimeKind.Utc);
        var patients = new List<EversensePatientDatum>
        {
            CreateFollowedPatient(userId: 42, glucose: 125, cgTime: latestTime.ToString("O"))
        };
        var history = new List<EversenseUserEvent>
        {
            new() { EventTypeId = 1, Value = 110, EventDate = "2026-10-16T10:00:00" },
            new() { EventTypeId = 1, Value = 118, EventDate = "2026-10-16T10:05:00" },
            new() { EventTypeId = 1, Value = 124, EventDate = "2026-10-16T10:10:00" },
            new() { EventTypeId = 10, Value = 121, EventDate = "2026-10-16T10:06:00" },
        };

        List<SensorGlucose> published = [];
        var publisherMock = CreatePublisher(records => published.AddRange(records));

        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] = CreateJsonResponse(history)
            },
            publisher: publisherMock.Object);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert — the history row at the latest reading's instant is replaced by the latest reading,
        // which carries the trend; the calibration row is not glucose.
        result.Success.Should().BeTrue();
        published.Select(r => r.Mgdl).Should().Equal([125, 110, 118], "the latest reading does not wait for the history");
        published[0].Direction.Should().Be(GlucoseDirection.Flat);

        fixture.RequestedUris.Should().Contain(u =>
            u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose &&
            u.Query.Contains("UserID=42") &&
            u.Query.Contains("startDate=") &&
            u.Query.Contains("endDate="));
    }

    /// <summary>A 404 ends the request at once, a 401 after one new sign-in, a 503 only after every attempt.</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound, ConnectorSyncReason.FetchFailed)]
    [InlineData(HttpStatusCode.Unauthorized, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ConnectorSyncReason.SourceUnavailable)]
    public async Task SyncDataAsync_HistoryUnavailable_PublishesTheLatestReadingAndFails(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        // Arrange
        var patients = new List<EversensePatientDatum>
        {
            CreateFollowedPatient(userId: 42, glucose: 125, cgTime: DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"))
        };

        var publisherMock = CreatePublisher();

        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    new HttpResponseMessage(status)
            },
            publisher: publisherMock.Object);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert
        result.ItemsSynced.Should().ContainKey(SyncDataType.Glucose).WhoseValue.Should().Be(1);
        result.Success.Should().BeFalse("history is missing");
        result.Reason.Should().Be(expected);
    }

    [Fact]
    public async Task SyncDataAsync_OusServer_ReadsFromOusDataHost()
    {
        // Arrange
        var patients = new List<EversensePatientDatum>
        {
            CreateFollowedPatient(userId: 42, glucose: 125, cgTime: DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"))
        };

        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>())
            },
            publisher: CreatePublisher().Object,
            server: "OUS");

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert
        var ousHost = new Uri(EversenseConstants.Servers.OusData).Host;
        fixture.RequestedUris.Should().NotBeEmpty().And.OnlyContain(u => u.Host == ousHost);
    }

    [Theory]
    [InlineData("US", GlucoseDirection.DoubleUp)]
    [InlineData("OUS", GlucoseDirection.DoubleDown)]
    public async Task SyncDataAsync_DoubleArrowTrend_FollowsTheConfiguredServer(string server, GlucoseDirection expected)
    {
        var patients = new List<EversensePatientDatum>
        {
            CreateFollowedPatient(userId: 42, glucose: 125, cgTime: DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"), trend: 6)
        };
        List<SensorGlucose>? published = null;

        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(patients),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>())
            },
            publisher: CreatePublisher(records => published = records.ToList()).Object,
            server: server);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        published.Should().ContainSingle().Which.Direction.Should().Be(expected);
    }

    #endregion

    #region History window Tests

    [Fact]
    public void HistoryWindows_LongCatchUp_SplitsIntoContiguousDays()
    {
        var now = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        var from = now.AddHours(-50);

        var windows = EversenseConnectorService.HistoryWindows(from, EversenseConnectorService.HistoryEnd(now), historyStart: null);

        windows.Should().HaveCount(3);
        windows[0].Start.Should().Be(from);
        windows.Zip(windows.Skip(1)).Should().OnlyContain(pair => pair.First.End == pair.Second.Start);
        windows[^1].End.Should().Be(now.AddMinutes(5));
    }

    [Fact]
    public void HistoryWindows_ClampsToTheHistoryStart()
    {
        var now = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        var historyStart = now.AddDays(-30);

        var windows = EversenseConnectorService.HistoryWindows(now.AddDays(-180), now, historyStart);

        windows[0].Start.Should().Be(historyStart);
    }

    [Fact]
    public void InitialSyncFloor_IsOneDayBeforeTheClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        var fixture = new ServiceFixture(clock: clock);

        fixture.FloorProbe.Floor.Should().Be(new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>An open request is the scheduled catch-up: it asks from the resume point, not a fixed window.</summary>
    [Theory]
    [InlineData(null, "2026-10-15T12%3A00%3A00")]
    [InlineData("2026-10-16T11:30:00Z", "2026-10-16T11%3A25%3A00")]
    public async Task SyncDataAsync_AnOpenRequest_AsksFromTheResumePoint(string? storedNewest, string expectedStart)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        var publisher = CreatePublisher();
        publisher.Setup(p => p.Glucose.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedNewest is null ? null : DateTime.Parse(storedNewest, null, System.Globalization.DateTimeStyles.AdjustToUniversal));
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] =
                    CreateJsonResponse(new List<EversensePatientDatum>
                    {
                        CreateFollowedPatient(userId: 42, glucose: 125, cgTime: "2026-10-16T11:58:00Z")
                    }),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>())
            },
            publisher: publisher.Object,
            clock: clock);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        var histories = fixture.RequestedUris.Where(u =>
            u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose).ToList();
        histories[^1].Query.Should().Contain($"startDate={expectedStart}");
        histories[0].Query.Should().Contain("endDate=2026-10-16T12%3A05%3A00");
    }

    [Fact]
    public async Task SyncDataAsync_ARangeOlderThanTheSourceServes_AsksFromTheHistoryReach()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] =
                    CreateJsonResponse(new List<EversensePatientDatum>
                    {
                        CreateFollowedPatient(userId: 42, glucose: 125, cgTime: "2026-10-16T11:58:00Z")
                    }),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>())
            },
            publisher: CreatePublisher().Object,
            clock: clock);
        var now = clock.GetUtcNow().UtcDateTime;

        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = now.AddDays(-180), To = now, DataTypes = [SyncDataType.Glucose] },
            fixture.Config, CancellationToken.None);

        fixture.RequestedUris.Last(u => u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose)
            .Query.Should().Contain("startDate=2026-09-16T12%3A00%3A00");
    }

    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_AsksFromTheDeclaredHistoryReachBeforeTheClock(string shape)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] =
                    CreateJsonResponse(new List<EversensePatientDatum>
                    {
                        CreateFollowedPatient(userId: 42, glucose: 125, cgTime: "2026-10-16T11:58:00Z")
                    }),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>())
            },
            publisher: CreatePublisher().Object,
            clock: clock);

        await fixture.Service.SyncDataAsync(
            NoLowerBound.Request(shape, clock.GetUtcNow().UtcDateTime, [SyncDataType.Glucose]),
            fixture.Config, CancellationToken.None);

        fixture.RequestedUris.Last(u => u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose)
            .Query.Should().Contain("startDate=2026-09-16T12%3A00%3A00");
    }

    private const string PatientJson =
        """[{"UserID":42,"userName":"patient@example.com","CurrentGlucose":125,"GlucoseTrend":3,"CGTime":"2026-10-16T11:58:00"}]""";

    private static async Task<(List<double> Stored, List<string> HistoryQueries)> SyncRangeAsync(
        DateTime from, DateTime to, string patientJson, params HttpResponseMessage[] historyAnswers)
    {
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            httpResponses: new()
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = FakeHttpHandler.Json(patientJson),
            },
            historyAnswers: historyAnswers,
            publisher: store,
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero)));

        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = to, DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        return (
            [.. store.Stored.Values.OfType<SensorGlucose>().OrderBy(r => r.Mills).Select(r => r.Mgdl)],
            [.. fixture.RequestedUris
                .Where(u => u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose)
                .Select(u => Uri.UnescapeDataString(u.Query))]);
    }

    private static HttpResponseMessage HistoryRow(string eventDate, int value) =>
        FakeHttpHandler.Json($$"""[{"EventTypeID":1,"Value":{{value}},"EventDate":"{{eventDate}}"}]""");

    [Fact]
    public async Task SyncDataAsync_ARange_AsksDayByDayFromItsEnd()
    {
        var (_, queries) = await SyncRangeAsync(
            new DateTime(2026, 10, 14, 13, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 15, 15, 30, 0, DateTimeKind.Utc),
            PatientJson, FakeHttpHandler.Json("[]"));

        queries.Should().Equal(
            "?UserID=42&startDate=2026-10-15T13:00:00&endDate=2026-10-15T15:30:00",
            "?UserID=42&startDate=2026-10-14T13:00:00&endDate=2026-10-15T13:00:00");
    }

    [Fact]
    public async Task SyncDataAsync_ADayOfTheHistoryFails_KeepsTheDaysOnBothSidesOfIt()
    {
        var (stored, queries) = await SyncRangeAsync(
            new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc),
            PatientJson,
            HistoryRow("2026-10-14T10:00:00", 130),
            FakeHttpHandler.Status(HttpStatusCode.NotFound),
            HistoryRow("2026-10-12T10:00:00", 110));

        stored.Should().Contain([110, 130]);
        queries.Should().HaveCount(3);
    }

    [Fact]
    public async Task SyncDataAsync_APatientWithoutAUserId_StoresTheLatestReadingAndAsksForNoHistory()
    {
        var (stored, queries) = await SyncRangeAsync(
            new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc),
            PatientJson.Replace("\"UserID\":42,", ""), FakeHttpHandler.Json("[]"));

        stored.Should().Equal(125);
        queries.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_TheHistoryIsBusyOnce_AsksAgain()
    {
        var (stored, _) = await SyncRangeAsync(
            new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc),
            PatientJson,
            FakeHttpHandler.Json("[]", HttpStatusCode.ServiceUnavailable),
            HistoryRow("2026-10-15T10:00:00", 110));

        stored.Should().Equal(110, 125);
    }

    /// <summary>
    /// A second scheduled run asks for history only from the first run's newest reading, less the
    /// catch-up overlap. Each run has its own service, as each scheduled run does.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncTwice_SecondRunAsksOnlyFromTheFirstRunsNewestReading()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        DateTime? newest = null;
        var publisher = CreatePublisher(records =>
            newest = DateTimeOffset.FromUnixTimeMilliseconds(records.Max(r => r.Mills)).UtcDateTime);
        publisher.Setup(p => p.Glucose.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => newest);
        ServiceFixture Run() => new(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] =
                    CreateJsonResponse(new List<EversensePatientDatum>
                    {
                        CreateFollowedPatient(userId: 42, glucose: 125, cgTime: "2026-10-16T11:58:00Z")
                    }),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>())
            },
            publisher: publisher.Object,
            clock: clock);

        var first = Run();
        await first.Service.SyncDataAsync(first.Config, CancellationToken.None);
        var second = Run();
        await second.Service.SyncDataAsync(second.Config, CancellationToken.None);

        newest.Should().Be(new DateTime(2026, 10, 16, 11, 58, 0, DateTimeKind.Utc));
        second.RequestedUris.Where(u => u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose)
            .Should().ContainSingle().Which.Query.Should().Contain("startDate=2026-10-16T11%3A53%3A00");
    }

    [Fact]
    public async Task SyncDataAsync_StampsTheLatestReadingWithTheClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        IReadOnlyList<SensorGlucose>? published = null;
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] =
                    CreateJsonResponse(new List<EversensePatientDatum>
                    {
                        CreateFollowedPatient(userId: 42, glucose: 125, cgTime: "2026-10-16T11:58:00Z")
                    }),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>())
            },
            publisher: CreatePublisher(records => published = records.ToList()).Object,
            clock: clock);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        published.Should().ContainSingle().Which.CreatedAt.Should().Be(clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task SyncDataAsync_SecondSyncOfTheSameHistory_StoresNoNewRow()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            httpResponses: new Dictionary<string, HttpResponseMessage>
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] =
                    CreateJsonResponse(new List<EversensePatientDatum>
                    {
                        CreateFollowedPatient(userId: 42, glucose: 125, cgTime: "2026-10-16T10:10:00Z")
                    }),
                [EversenseConstants.Endpoints.GetFollowingUserSensorGlucose] =
                    CreateJsonResponse(new List<EversenseUserEvent>
                    {
                        new() { EventTypeId = 1, Value = 110, EventDate = "2026-10-16T10:00:00" },
                        new() { EventTypeId = 1, Value = 118, EventDate = "2026-10-16T10:05:00" },
                    })
            },
            publisher: store);
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        stored.Should().HaveCount(3);
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    #endregion

    #region Test Infrastructure

    private static EversensePatientDatum CreateFollowedPatient(
        int userId, int glucose, string cgTime, int trend = 3, string userName = "patient@example.com") => new()
    {
        UserId = userId,
        UserName = userName,
        CurrentGlucose = glucose,
        GlucoseTrend = trend,
        CgTime = cgTime,
        IsTransmitterConnected = true
    };

    private static Mock<IConnectorPublisher> CreatePublisher(Action<IEnumerable<SensorGlucose>>? onPublish = null)
    {
        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);
        publisherMock.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());
        publisherMock.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(),
                It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => onPublish?.Invoke(records))
            .ReturnsAsync(true);
        return publisherMock;
    }

    private static HttpResponseMessage CreateJsonResponse<T>(T content, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        var json = JsonSerializer.Serialize(content);
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }

    /// <summary>
    /// Test-friendly token provider that returns a predetermined token without making HTTP calls.
    /// Overrides AcquireTokenAsync so the base class GetValidTokenAsync returns our token.
    /// </summary>
    private sealed class FakeEversenseAuthTokenProvider : EversenseAuthTokenProvider
    {
        private readonly string? _tokenToReturn;

        public FakeEversenseAuthTokenProvider(string? tokenToReturn)
            : base(
                new HttpClient(),
                new Nocturne.Connectors.Core.Services.ConnectorTokenCache(TimeProvider.System),
                new Nocturne.Connectors.Core.Services.ConnectorServerResolver<EversenseConnectorConfiguration>(null, null, null),
                ResolvedTenant.Accessor(),
                NullLogger<EversenseAuthTokenProvider>.Instance,
                Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
        {
            _tokenToReturn = tokenToReturn;
        }

        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            EversenseConnectorConfiguration config, CancellationToken cancellationToken)
        {
            if (_tokenToReturn != null)
                return Task.FromResult<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>(
                    (_tokenToReturn, DateTime.UtcNow.AddHours(1), null));

            return Task.FromResult<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>(
                (null, DateTime.MinValue, null));
        }
    }

    /// <summary>
    /// A scheduled run with glucose switched off has nothing to fetch, so it succeeds, calls nothing at
    /// Eversense and reads no resume point.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_GlucoseOff_SucceedsWithoutAVendorCallOrAResumePoint()
    {
        var glucose = new Mock<IGlucosePublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        var fixture = new ServiceFixture(publisher: publisher.Object);
        fixture.Config.SyncGlucose = false;

        var result = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        fixture.RequestedUris.Should().BeEmpty();
        glucose.Verify(
            g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// One Eversense account over several scheduled runs: what is stored, the state kept between runs, and
    /// which minutes of history the source answers.
    /// </summary>
    private sealed class HistoryRuns
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;
        public InMemoryConnectorStateStore State { get; init; } = new();
        public DateTime? Newest { get; set; }
        /// <summary>Whether the store takes a batch that holds a reading of this time.</summary>
        public Func<DateTime, bool> Saves { get; set; } = _ => true;

        /// <summary>Whether the source answers a window, by its start and end; it answers 404 to any other.</summary>
        public Func<DateTime, DateTime, bool> Answers { get; set; } = (_, _) => true;

        public HttpStatusCode Refusal { get; set; } = HttpStatusCode.NotFound;

        /// <summary>Runs as a history request arrives, with the window's start.</summary>
        public Func<DateTime, CancellationToken, Task> OnHistory { get; set; } = (_, _) => Task.CompletedTask;

        public int UserId { get; set; } = 42;
        public string UserName { get; set; } = "patient@example.com";
        public int MaxRetryAttempts { get; init; } = 3;
        public IRetryDelayStrategy Delays { get; init; } = Mock.Of<IRetryDelayStrategy>();
        public JsonNode? Owed => State.Vendor.GetValueOrDefault("history-owed");

        public List<(DateTime Start, DateTime End)> Asked { get; } = [];
        public List<DateTime> Stored { get; } = [];

        /// <summary>Runs one sync, by its own service as each scheduled run is, with a new latest reading.</summary>
        public async Task<SyncResult> RunAsync(SyncRequest? request = null, CancellationToken cancellationToken = default)
        {
            Asked.Clear();
            var publisher = CreatePublisher();
            publisher.Setup(p => p.State).Returns(State);
            publisher.Setup(p => p.Glucose.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Newest);
            publisher.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                    It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<SensorGlucose> records, string _, WriteOrigin _, CancellationToken _) =>
                {
                    if (!records.All(r => Saves(r.Timestamp)))
                        return false;
                    Stored.AddRange(records.Select(r => r.Timestamp));
                    Newest = Stored.Max();
                    return true;
                });
            var fixture = new ServiceFixture(publisher: publisher.Object, clock: Clock, delays: Delays);
            fixture.Config.MaxRetryAttempts = MaxRetryAttempts;
            fixture.Handler
                .On(EversenseConstants.Endpoints.GetFollowingPatientList, CreateJsonResponse(new List<EversensePatientDatum>
                {
                    CreateFollowedPatient(userId: UserId, glucose: 125, cgTime: Now.AddMinutes(-2).ToString("O"), userName: UserName)
                }))
                .OnAsync(EversenseConstants.Endpoints.GetFollowingUserSensorGlucose, async (http, requestToken) =>
                {
                    var query = System.Web.HttpUtility.ParseQueryString(http.RequestUri!.Query);
                    var (start, end) = (At(query["startDate"]!), At(query["endDate"]!));
                    Asked.Add((start, end));
                    await OnHistory(start, requestToken);
                    if (!Answers(start, end))
                        return new HttpResponseMessage(Refusal);
                    // One reading in the middle of the window stands for the readings of it.
                    return CreateJsonResponse(new List<EversenseUserEvent>
                    {
                        new() { EventTypeId = 1, Value = 110, EventDate = (start + (end - start) / 2).ToString("yyyy-MM-ddTHH:mm:ss") }
                    });
                });
            return await fixture.Service.SyncDataAsync(
                request ?? new SyncRequest(), fixture.Config, cancellationToken);
        }

        private static DateTime At(string value) => DateTime.ParseExact(
            value, EversenseConstants.HistoryDateFormat, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
    }

    /// <summary>
    /// The latest reading is stored although the history before it failed, which moves the resume point past
    /// the history. The next runs ask for that stretch again until it is read, and then no more.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncs_AskAgainForHistoryThatFailed_UntilItIsRead()
    {
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 16, 6, 0, 0, DateTimeKind.Utc), Answers = (_, _) => false };
        var owedFrom = new DateTime(2026, 10, 16, 5, 55, 0, DateTimeKind.Utc);
        var owedTo = runs.Now.AddMinutes(5);

        (await runs.RunAsync()).Success.Should().BeFalse();
        runs.Stored.Should().Equal(runs.Now.AddMinutes(-2));

        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        (await runs.RunAsync()).Success.Should().BeFalse();
        runs.Asked.Should().ContainSingle("owed history is not asked for while the newest does not answer")
            .Which.End.Should().Be(runs.Now.AddMinutes(5));
        owedTo = runs.Now.AddMinutes(5);

        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        runs.Answers = (_, _) => true;
        var recovered = await runs.RunAsync();
        recovered.Success.Should().BeTrue(string.Join("; ", recovered.Errors));
        runs.Asked.Should().HaveCount(2).And.Contain((owedFrom, owedTo));
        runs.Owed.Should().BeNull();

        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        await runs.RunAsync();
        runs.Asked.Should().ContainSingle().Which.Start.Should().Be(runs.Now.AddMinutes(-12));
    }

    /// <summary>
    /// A day the source never answers is passed over: the days on both sides are stored, and each later run
    /// asks for that day alone.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_ADayThatDoesNotAnswer_HoldsBackNoOtherDay()
    {
        var from = new DateTime(2026, 10, 12, 12, 0, 0, DateTimeKind.Utc);
        var runs = new HistoryRuns { Newest = from.AddMinutes(5) };
        var dead = from.AddDays(1).AddHours(12);
        runs.Answers = (start, end) => !(start <= dead && dead < end);

        (await runs.RunAsync()).Success.Should().BeFalse();
        runs.Stored.Should().HaveCount(5, "three days, the last five minutes and the latest reading")
            .And.NotContain(at => at >= from.AddDays(1) && at < from.AddDays(2));

        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        (await runs.RunAsync()).Success.Should().BeFalse();
        runs.Asked.Should().HaveCount(2).And.Contain((from.AddDays(1), from.AddDays(2)));

        runs.Answers = (_, _) => true;
        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        (await runs.RunAsync()).Success.Should().BeTrue();
        runs.Asked.Should().HaveCount(2).And.Contain((from.AddDays(1), from.AddDays(2)));
        runs.Owed.Should().BeNull();
    }

    /// <summary>History that was read but not saved is still owed, whether or not the latest reading was saved.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledSync_OwedHistoryWhoseSaveFailed_IsStillOwed(bool latestSaves)
    {
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 16, 6, 0, 0, DateTimeKind.Utc), Answers = (_, _) => false };
        await runs.RunAsync();
        var owed = runs.Owed!.ToJsonString();
        runs.Answers = (_, _) => true;
        runs.Saves = at => latestSaves && at == runs.Now.AddMinutes(-2);

        (await runs.RunAsync()).Success.Should().BeFalse();

        runs.Owed!.ToJsonString().Should().Be(owed);
    }

    /// <summary>
    /// What is owed is stored before the latest reading. When it cannot be, nothing is published, so the
    /// resume point stays below the history that failed.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_WhenWhatIsOwedCannotBeStored_PublishesNothing()
    {
        var runs = new HistoryRuns
        {
            Newest = new DateTime(2026, 10, 16, 6, 0, 0, DateTimeKind.Utc),
            Answers = (_, _) => false,
            State = new InMemoryConnectorStateStore { BeforeWrite = _ => throw new TimeoutException("the store is down") },
        };

        (await runs.RunAsync()).Success.Should().BeFalse();

        runs.Stored.Should().BeEmpty();
    }

    /// <summary>Eversense serves no more than its history reach, so older history is owed no longer.</summary>
    [Fact]
    public async Task ScheduledSync_OwedHistoryOlderThanTheReach_IsDropped()
    {
        var runs = new HistoryRuns();
        runs.Newest = runs.Now.AddMinutes(-5);
        runs.State.Vendor["history-owed"] = JsonSerializer.SerializeToNode(
            new { runs.UserId, From = runs.Now.AddDays(-32), To = runs.Now.AddDays(-31) })!;

        (await runs.RunAsync()).Success.Should().BeTrue();

        runs.Asked.Should().ContainSingle();
        runs.Owed.Should().BeNull();
    }

    /// <summary>
    /// A range someone asks for also stores the latest reading. The stretch between the newest reading
    /// stored before it and now, which the range did not read, is asked for by the next scheduled run.
    /// </summary>
    [Fact]
    public async Task ARangeInThePast_LeavesTheHistorySinceTheNewestStoredReadingOwed()
    {
        var newest = new DateTime(2026, 10, 16, 6, 0, 0, DateTimeKind.Utc);
        var runs = new HistoryRuns { Newest = newest };
        var range = new SyncRequest
        {
            From = newest.AddDays(-4),
            To = newest.AddDays(-3),
            DataTypes = [SyncDataType.Glucose],
        };

        (await runs.RunAsync(range)).Success.Should().BeTrue();
        runs.Asked.Should().Equal((range.From!.Value, range.To!.Value));
        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        (await runs.RunAsync()).Success.Should().BeTrue();

        runs.Asked.Should().Contain((newest.AddMinutes(-5), new DateTime(2026, 10, 16, 12, 5, 0, DateTimeKind.Utc)));
        runs.Owed.Should().BeNull();
    }

    /// <summary>
    /// Every request of history that hangs or answers 503, and the waits between attempts, come after the
    /// latest reading and the newest history are stored.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_OwedHistoryThatDoesNotAnswer_DelaysNoNewReading()
    {
        var delays = new Mock<IRetryDelayStrategy>();
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 14, 6, 0, 0, DateTimeKind.Utc), Answers = (_, _) => false, Delays = delays.Object };
        await runs.RunAsync();
        delays.Invocations.Clear();
        runs.Stored.Clear();
        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        var current = runs.Now.AddMinutes(-12);
        var storedWhenOwedWasAsked = new List<int>();
        runs.Answers = (start, _) => start == current;
        runs.Refusal = HttpStatusCode.ServiceUnavailable;
        runs.OnHistory = (start, _) =>
        {
            if (start != current)
                storedWhenOwedWasAsked.Add(runs.Stored.Count);
            return Task.CompletedTask;
        };

        var result = await runs.RunAsync();

        result.Success.Should().BeFalse();
        storedWhenOwedWasAsked.Should().HaveCount(3).And.OnlyContain(stored => stored == 2);
        delays.Invocations.Should().BeEmpty("owed history gets one attempt in a run");
    }

    /// <summary>A history feed that hangs ends by its own limit, and one that outlasts the run costs no reading.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledSync_HistoryThatHangs_StoresTheLatestReadingAndStaysOwed(bool runEnds)
    {
        using var run = new CancellationTokenSource();
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 16, 6, 0, 0, DateTimeKind.Utc) };
        runs.OnHistory = async (_, requestToken) =>
        {
            var hangs = Task.Delay(Timeout.Infinite, requestToken);
            if (runEnds)
                await run.CancelAsync();
            else
                runs.Clock.Advance(EversenseConnectorService.HistoryRequestTimeout);
            await hangs;
        };

        if (runEnds)
            await FluentActions.Awaiting(() => runs.RunAsync(cancellationToken: run.Token)).Should().ThrowAsync<OperationCanceledException>();
        else
            (await runs.RunAsync()).Reason.Should().NotBeNull();

        runs.Stored.Should().ContainSingle();
        runs.Owed!["From"]!.GetValue<DateTime>().Should().Be(new DateTime(2026, 10, 16, 5, 55, 0, DateTimeKind.Utc));
    }

    /// <summary>A read stops after a few windows that fail, so a feed that is down is not asked for every day.</summary>
    [Fact]
    public async Task ScheduledSync_AFeedThatIsDown_IsAskedForAFewWindowsOnly()
    {
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 2, 6, 0, 0, DateTimeKind.Utc), Answers = (_, _) => false };

        await runs.RunAsync();

        runs.Asked.Should().HaveCount(EversenseConnectorService.FailedWindowLimit);
        runs.Owed!["From"]!.GetValue<DateTime>().Should().Be(new DateTime(2026, 10, 2, 5, 55, 0, DateTimeKind.Utc));
    }

    /// <summary>The newest window alone is asked for again, and not as often as the retry setting allows a request.</summary>
    [Fact]
    public async Task ScheduledSync_AFeedThatIsBusy_IsAskedAgainForTheNewestWindowOnly()
    {
        var runs = new HistoryRuns
        {
            Newest = new DateTime(2026, 10, 2, 6, 0, 0, DateTimeKind.Utc),
            Answers = (_, _) => false,
            Refusal = HttpStatusCode.ServiceUnavailable,
            MaxRetryAttempts = 10,
        };

        await runs.RunAsync();

        var attempts = runs.Asked.GroupBy(window => window.End).OrderByDescending(window => window.Key)
            .Select(window => window.Count()).ToList();
        attempts.Should().HaveCount(EversenseConnectorService.FailedWindowLimit);
        attempts[0].Should().BeInRange(2, 9);
        attempts.Skip(1).Should().OnlyContain(count => count == 1);
    }

    /// <summary>A day of readings a minute apart is one answer. None of it is left out, since nothing asks for it again.</summary>
    [Fact]
    public async Task SyncDataAsync_ALongAnswerOfTheHistory_IsStoredWhole()
    {
        var start = new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc);
        var readings = Enumerable.Range(0, 1440).Select(minute => new EversenseUserEvent
        {
            EventTypeId = 1, Value = 110, EventDate = start.AddMinutes(minute).ToString("s", System.Globalization.CultureInfo.InvariantCulture),
        }).ToList();
        var stored = new List<SensorGlucose>();
        var fixture = new ServiceFixture(
            httpResponses: new()
            {
                [EversenseConstants.Endpoints.GetFollowingPatientList] = CreateJsonResponse(new List<EversensePatientDatum>
                {
                    CreateFollowedPatient(userId: 42, glucose: 0, cgTime: "0001-01-01T00:00:00"),
                }),
            },
            historyAnswers: [CreateJsonResponse(readings)],
            publisher: CreatePublisher(records => stored.AddRange(records)).Object,
            clock: new FakeTimeProvider(new DateTimeOffset(start.AddDays(1), TimeSpan.Zero)));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = start, To = start.AddDays(1), DataTypes = [SyncDataType.Glucose] },
            fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        stored.Select(reading => reading.Timestamp).Should().BeEquivalentTo(
            Enumerable.Range(0, 1440).Select(minute => start.AddMinutes(minute)));
    }

    /// <summary>
    /// A range that reads everything since the newest stored reading pays nothing off of older history that is
    /// owed, which the next scheduled run still asks for.
    /// </summary>
    [Fact]
    public async Task ARangeUpToNow_LeavesOlderHistoryOwed()
    {
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 15, 6, 0, 0, DateTimeKind.Utc), Answers = (_, _) => false };
        await runs.RunAsync();
        runs.Answers = (_, _) => true;

        (await runs.RunAsync(new SyncRequest
        {
            From = runs.Now.AddHours(-1),
            To = runs.Now,
            DataTypes = [SyncDataType.Glucose],
        })).Success.Should().BeTrue();

        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        (await runs.RunAsync()).Success.Should().BeTrue();

        runs.Asked.Should().Contain(window => window.Start == new DateTime(2026, 10, 15, 5, 55, 0, DateTimeKind.Utc));
        runs.Owed.Should().BeNull();
    }

    /// <summary>
    /// Owed history that answers slowly is read for a part of the run only: what was read is stored, and the
    /// rest stays owed.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_OwedHistoryThatAnswersSlowly_StopsWhenItsTimeIsSpent()
    {
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 2, 6, 0, 0, DateTimeKind.Utc), Answers = (_, _) => false };
        await runs.RunAsync();
        runs.Clock.Advance(TimeSpan.FromMinutes(5));
        runs.Answers = (_, _) => true;
        runs.OnHistory = (_, _) =>
        {
            runs.Clock.Advance(TimeSpan.FromSeconds(19));
            return Task.CompletedTask;
        };

        (await runs.RunAsync()).Success.Should().BeTrue();

        runs.Asked.Should().HaveCount(5, "each took 19 of the 90 seconds");
        runs.Owed!["From"]!.GetValue<DateTime>().Should().Be(new DateTime(2026, 10, 2, 5, 55, 0, DateTimeKind.Utc));
        runs.Owed["To"]!.GetValue<DateTime>().Should().Be(runs.Asked[^1].Start);
    }

    /// <summary>A feed that says it limits the rate is not asked for another window in that run.</summary>
    [Fact]
    public async Task ScheduledSync_HistoryThatIsRateLimited_StopsAtOnce()
    {
        var runs = new HistoryRuns
        {
            Newest = new DateTime(2026, 10, 2, 6, 0, 0, DateTimeKind.Utc),
            Answers = (_, _) => false,
            Refusal = HttpStatusCode.TooManyRequests,
        };

        var result = await runs.RunAsync();

        result.Reason.Should().Be(ConnectorSyncReason.RateLimited);
        runs.Asked.Distinct().Should().ContainSingle();
    }

    /// <summary>
    /// The history owed belongs to one person. After the account is set to follow another, that stretch is
    /// not read from the new one, whose readings would lie between those of the first.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_WhenTheOnePatientIsAnotherThanBefore_StoresNothing()
    {
        var runs = new HistoryRuns();
        (await runs.RunAsync()).Success.Should().BeTrue();
        var stored = runs.Stored.Count;
        runs.UserId = 43;
        runs.Clock.Advance(TimeSpan.FromMinutes(5));

        var result = await runs.RunAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.OtherPersonListed);
        runs.Asked.Should().BeEmpty();
        runs.Stored.Should().HaveCount(stored);
    }

    [Fact]
    public async Task ScheduledSync_WhenTheListLeavesOutThePatientsId_StoresTheSamePatient()
    {
        var runs = new HistoryRuns();
        foreach (var userId in new[] { 42, 0, 42 })
        {
            runs.UserId = userId;
            var stored = runs.Stored.Count;

            (await runs.RunAsync()).Success.Should().BeTrue();

            runs.Stored.Count.Should().BeGreaterThan(stored);
            runs.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        runs.UserId = 0;
        runs.UserName = "another@example.com";
        (await runs.RunAsync()).Reason.Should().Be(ConnectorSyncReason.OtherPersonListed);
    }

    [Fact]
    public async Task ScheduledSync_AnotherPatient_OwesNothingOfTheFirst()
    {
        var runs = new HistoryRuns { Newest = new DateTime(2026, 10, 16, 6, 0, 0, DateTimeKind.Utc), Answers = (_, _) => false };
        await runs.RunAsync();
        runs.Answers = (_, _) => true;
        runs.UserId = 43;
        runs.State.Vendor.Remove(FollowedPerson.VendorStateKey);
        runs.Clock.Advance(TimeSpan.FromMinutes(5));

        (await runs.RunAsync()).Success.Should().BeTrue();

        runs.Asked.Should().ContainSingle().Which.Start.Should().Be(runs.Now.AddMinutes(-12));
        runs.Owed.Should().BeNull();
    }

    /// <summary>
    /// Encapsulates all the dependencies needed to construct an EversenseConnectorService for testing.
    /// </summary>
    private sealed class ServiceFixture
    {
        public EversenseConnectorService Service { get; }
        public FloorProbeService FloorProbe { get; }
        public EversenseConnectorConfiguration Config { get; }
        public FakeHttpHandler Handler { get; } = new();
        public IReadOnlyList<Uri> RequestedUris => [.. Handler.Requests.Select(r => r.Uri!)];

        public ServiceFixture(
            string? tokenToReturn = "valid-token",
            Dictionary<string, HttpResponseMessage>? httpResponses = null,
            HttpResponseMessage[]? historyAnswers = null,
            IConnectorPublisher? publisher = null,
            ILogger<EversenseConnectorService>? serviceLogger = null,
            string? patientUsername = null,
            string server = "US",
            TimeProvider? clock = null,
            IRetryDelayStrategy? delays = null)
        {
            Config = new EversenseConnectorConfiguration
            {
                Username = "test@example.com",
                Password = "test-password",
                PatientUsername = patientUsername,
                Server = server,
            };

            foreach (var (path, response) in httpResponses ?? [])
                Handler.On(path, response);
            if (historyAnswers != null)
                Handler.On(EversenseConstants.Endpoints.GetFollowingUserSensorGlucose, historyAnswers);
            var httpClient = new HttpClient(Handler)
            {
                BaseAddress = new Uri("https://test.eversensedms.com")
            };

            var tokenProvider = new FakeEversenseAuthTokenProvider(tokenToReturn);
            var retryStrategy = delays ?? Mock.Of<IRetryDelayStrategy>();
            var logger = serviceLogger ?? NullLogger<EversenseConnectorService>.Instance;

            Service = new EversenseConnectorService(
                httpClient,
                new Nocturne.Connectors.Core.Services.ConnectorServerResolver<EversenseConnectorConfiguration>(null, null, null),
                logger,
                retryStrategy,
                tokenProvider,
                clock ?? TimeProvider.System,
                publisher);
            FloorProbe = new FloorProbeService(
                httpClient,
                new Nocturne.Connectors.Core.Services.ConnectorServerResolver<EversenseConnectorConfiguration>(null, null, null),
                logger,
                retryStrategy,
                tokenProvider,
                clock ?? TimeProvider.System);
        }
    }

    private sealed class FloorProbeService(
        HttpClient httpClient,
        Nocturne.Connectors.Core.Interfaces.IConnectorServerResolver<EversenseConnectorConfiguration> serverResolver,
        ILogger<EversenseConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        EversenseAuthTokenProvider tokenProvider,
        TimeProvider clock)
        : EversenseConnectorService(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, clock)
    {
        public DateTime? Floor => InitialSyncFloor;
    }

    #endregion
}
