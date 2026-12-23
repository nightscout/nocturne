using System.Net;
using System.Text.Json;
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
    #region SelectPatient Tests

    [Fact]
    public void SelectPatient_SinglePatient_AutoSelects()
    {
        var patients = new List<EversensePatientDatum>
        {
            new() { UserName = "only@example.com", CurrentGlucose = 100, IsTransmitterConnected = true }
        };

        var result = EversenseConnectorService.SelectPatient(patients, patientUsername: null);

        result.Should().NotBeNull();
        result!.UserName.Should().Be("only@example.com");
    }

    [Fact]
    public void SelectPatient_MultiplePatients_WithConfiguredUsername_SelectsMatch()
    {
        var patients = new List<EversensePatientDatum>
        {
            new() { UserName = "alice@example.com", CurrentGlucose = 100, IsTransmitterConnected = true },
            new() { UserName = "bob@example.com", CurrentGlucose = 110, IsTransmitterConnected = true }
        };

        var result = EversenseConnectorService.SelectPatient(patients, patientUsername: "bob@example.com");

        result.Should().NotBeNull();
        result!.UserName.Should().Be("bob@example.com");
    }

    [Fact]
    public void SelectPatient_MultiplePatients_CaseInsensitiveMatch()
    {
        var patients = new List<EversensePatientDatum>
        {
            new() { UserName = "Alice@Example.com", CurrentGlucose = 100, IsTransmitterConnected = true },
            new() { UserName = "bob@example.com", CurrentGlucose = 110, IsTransmitterConnected = true }
        };

        var result = EversenseConnectorService.SelectPatient(patients, patientUsername: "alice@example.com");

        result.Should().NotBeNull();
        result!.UserName.Should().Be("Alice@Example.com");
    }

    [Fact]
    public void SelectPatient_MultiplePatients_NoConfiguredUsername_ReturnsNull()
    {
        var patients = new List<EversensePatientDatum>
        {
            new() { UserName = "alice@example.com", CurrentGlucose = 100, IsTransmitterConnected = true },
            new() { UserName = "bob@example.com", CurrentGlucose = 110, IsTransmitterConnected = true }
        };

        var result = EversenseConnectorService.SelectPatient(patients, patientUsername: null);

        result.Should().BeNull();
    }

    [Fact]
    public void SelectPatient_MultiplePatients_UsernameNotFound_ReturnsNull()
    {
        var patients = new List<EversensePatientDatum>
        {
            new() { UserName = "alice@example.com", CurrentGlucose = 100, IsTransmitterConnected = true },
            new() { UserName = "bob@example.com", CurrentGlucose = 110, IsTransmitterConnected = true }
        };

        var result = EversenseConnectorService.SelectPatient(patients, patientUsername: "charlie@example.com");

        result.Should().BeNull();
    }

    [Fact]
    public void SelectPatient_EmptyList_ReturnsNull()
    {
        var patients = new List<EversensePatientDatum>();

        var result = EversenseConnectorService.SelectPatient(patients, patientUsername: null);

        result.Should().BeNull();
    }

    #endregion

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
    public async Task SyncDataAsync_PatientListUnreachable_ReportsFailureWithoutCredentialWording(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        // Arrange — the API call fails at the transport layer, not as a refused credential, so the
        // error must not send the tenant to re-enter a working password.
        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);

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

    [Theory]
    [InlineData(null)]
    [InlineData("someone-else@example.com")]
    public async Task SyncDataAsync_MultiplePatientsWithNoneNamed_ReportsUnhealthyWithNames(string? patientUsername)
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

        // Assert — ambiguous selection is surfaced as unhealthy, naming the available patients
        // so the user knows which username to configure.
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.Should().Contain("alice@example.com").And.Contain("bob@example.com");
        result.Reason.Should().Be(ConnectorSyncReason.EversenseFollowsSeveral);

        publisherMock.Verify(p => p.Glucose.PublishSensorGlucoseAsync(
            It.IsAny<IEnumerable<SensorGlucose>>(),
            It.IsAny<string>(),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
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

        List<SensorGlucose>? published = null;
        var publisherMock = CreatePublisher(records => published = records.ToList());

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
        published.Should().NotBeNull();
        published!.Select(r => r.Mgdl).Should().Equal(110, 118, 125);
        published.Last().Direction.Should().Be(GlucoseDirection.Flat);

        fixture.RequestedUris.Should().Contain(u =>
            u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose &&
            u.Query.Contains("UserID=42") &&
            u.Query.Contains("startDate=") &&
            u.Query.Contains("endDate="));
    }

    [Fact]
    public async Task SyncDataAsync_HistoryUnavailable_StillPublishesLatestReading()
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
                    new HttpResponseMessage(HttpStatusCode.NotFound)
            },
            publisher: publisherMock.Object);

        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        // Act
        var result = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        // Assert
        result.ItemsSynced.Should().ContainKey(SyncDataType.Glucose).WhoseValue.Should().Be(1);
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

        var windows = EversenseConnectorService.HistoryWindows(from, to: null, now, historyStart: null);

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

        var windows = EversenseConnectorService.HistoryWindows(now.AddDays(-180), to: null, now, historyStart);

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
        histories[0].Query.Should().Contain($"startDate={expectedStart}");
        histories[^1].Query.Should().Contain("endDate=2026-10-16T12%3A05%3A00");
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

        fixture.RequestedUris.First(u => u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose)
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

        fixture.RequestedUris.First(u => u.AbsolutePath == EversenseConstants.Endpoints.GetFollowingUserSensorGlucose)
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
    public async Task SyncDataAsync_ARange_AsksDayByDayUpToItsEnd()
    {
        var (_, queries) = await SyncRangeAsync(
            new DateTime(2026, 10, 14, 13, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 15, 15, 30, 0, DateTimeKind.Utc),
            PatientJson, FakeHttpHandler.Json("[]"));

        queries.Should().Equal(
            "?UserID=42&startDate=2026-10-14T13:00:00&endDate=2026-10-15T13:00:00",
            "?UserID=42&startDate=2026-10-15T13:00:00&endDate=2026-10-15T15:30:00");
    }

    [Fact]
    public async Task SyncDataAsync_ADayOfTheHistoryFails_KeepsTheDaysBeforeItAndReadsNoneAfterIt()
    {
        var (stored, queries) = await SyncRangeAsync(
            new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc),
            PatientJson,
            HistoryRow("2026-10-12T10:00:00", 110),
            FakeHttpHandler.Status(HttpStatusCode.NotFound),
            HistoryRow("2026-10-14T10:00:00", 130));

        stored.Should().Equal(110, 125);
        queries.Should().HaveCount(2);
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

    [Fact]
    public async Task SyncDataAsync_EversenseStaysBusy_IsAFailedRun()
    {
        var fixture = new ServiceFixture(httpResponses: new()
        {
            [EversenseConstants.Endpoints.GetFollowingPatientList] = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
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

    private static EversensePatientDatum CreateFollowedPatient(int userId, int glucose, string cgTime, int trend = 3) => new()
    {
        UserId = userId,
        UserName = "patient@example.com",
        CurrentGlucose = glucose,
        GlucoseTrend = trend,
        CgTime = cgTime,
        IsTransmitterConnected = true
    };

    private static Mock<IConnectorPublisher> CreatePublisher(Action<IEnumerable<SensorGlucose>>? onPublish = null)
    {
        var publisherMock = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisherMock.Setup(p => p.IsAvailable).Returns(true);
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
    /// Encapsulates all the dependencies needed to construct an EversenseConnectorService for testing.
    /// </summary>
    private sealed class ServiceFixture
    {
        private readonly FakeHttpHandler _handler;

        public EversenseConnectorService Service { get; }
        public FloorProbeService FloorProbe { get; }
        public EversenseConnectorConfiguration Config { get; }
        public IReadOnlyList<Uri> RequestedUris => [.. _handler.Requests.Select(r => r.Uri!)];

        public ServiceFixture(
            string? tokenToReturn = "valid-token",
            Dictionary<string, HttpResponseMessage>? httpResponses = null,
            HttpResponseMessage[]? historyAnswers = null,
            IConnectorPublisher? publisher = null,
            ILogger<EversenseConnectorService>? serviceLogger = null,
            string? patientUsername = null,
            string server = "US",
            TimeProvider? clock = null)
        {
            Config = new EversenseConnectorConfiguration
            {
                Username = "test@example.com",
                Password = "test-password",
                PatientUsername = patientUsername,
                Server = server,
            };

            _handler = new FakeHttpHandler();
            foreach (var (path, response) in httpResponses ?? [])
                _handler.On(path, response);
            if (historyAnswers != null)
                _handler.On(EversenseConstants.Endpoints.GetFollowingUserSensorGlucose, historyAnswers);
            var httpClient = new HttpClient(_handler)
            {
                BaseAddress = new Uri("https://test.eversensedms.com")
            };

            var tokenProvider = new FakeEversenseAuthTokenProvider(tokenToReturn);
            var retryStrategy = Mock.Of<IRetryDelayStrategy>();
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
