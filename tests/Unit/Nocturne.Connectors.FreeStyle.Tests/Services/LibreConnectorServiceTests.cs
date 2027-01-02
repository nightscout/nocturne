using Nocturne.Core.Models.Connectors;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.FreeStyle.Tests.Services;

public class LibreConnectorServiceTests
{
    [Fact]
    public async Task SyncDataAsync_ReauthenticationFails_ReportsAFailedSyncRatherThanAnEmptyOne()
    {
        var fixture = new ServiceFixture(signIns: new SignIns { Accepted = 0 });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().NotBeEmpty();
        fixture.Publisher.Verify(p => p.Glucose.PublishSensorGlucoseAsync(
            It.IsAny<IEnumerable<SensorGlucose>>(),
            It.IsAny<string>(),
            It.IsAny<WriteOrigin>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncDataAsync_ReauthenticationSucceedsWithNoNewReadings_ReportsSuccess()
    {
        var fixture = new ServiceFixture(
            connectionsJson: "{\"data\":[{\"patientId\":\"p1\",\"firstName\":\"A\",\"lastName\":\"B\"}]}",
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"2024-01-01T00:00:00.000Z\",\"valueInMgPerDl\":0,\"trendArrow\":0}},"
                       + "\"graphData\":[]}}");

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(0);
    }

    private const string OneReading =
        "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
        + "{\"factoryTimestamp\":\"1/1/2024 12:10:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3}},"
        + "\"graphData\":[{\"factoryTimestamp\":\"1/1/2024 12:05:00 AM\",\"valueInMgPerDl\":105,\"trendArrow\":3}]}}";

    private static ServiceFixture WithAnswers(
        SignIns signIns,
        Func<string, HttpResponseMessage> connections,
        Func<string, HttpResponseMessage> graph)
    {
        static string TokenOf(HttpRequestMessage request) => request.Headers.Authorization!.Parameter!;

        var fixture = new ServiceFixture(
            signIns: signIns, clock: new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero)));
        fixture.Handler.On("/graph", request => graph(TokenOf(request)));
        fixture.Handler.On(LibreLinkUpConstants.ApiPaths.Connections, request => connections(TokenOf(request)));
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return fixture;
    }

    private static HttpResponseMessage RefusedUnless(bool accepted, string body) =>
        accepted ? FakeHttpHandler.Json(body) : FakeHttpHandler.Status(HttpStatusCode.Unauthorized);

    /// <summary>
    /// LibreLinkUp can end a session hours before the expiry Nocturne caches it under. Whichever of the
    /// two requests it refuses, the run signs in once more and reads with the new session.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_LibreEndedTheSession_SignsInAgainAndReadsWithTheNewSession(bool atConnections)
    {
        var signIns = new SignIns();
        var fixture = WithAnswers(
            signIns,
            token => RefusedUnless(!atConnections || token == "token-2", Connections),
            token => RefusedUnless(token == "token-2", OneReading));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(2);
        signIns.Count.Should().Be(2);
    }

    [Fact]
    public async Task SyncDataAsync_LibreRefusesTheConnectionsOfTheNewSessionToo_EndsTheRunAfterOneNewSignIn()
    {
        var signIns = new SignIns();
        var fixture = WithAnswers(
            signIns, _ => RefusedUnless(false, Connections), _ => FakeHttpHandler.Json(OneReading));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AccessRefused);
        signIns.Count.Should().Be(2);
        fixture.Handler.CallsTo("/graph").Should().Be(0);
    }

    /// <summary>
    /// The one new sign-in is for the run, not for each request: a graph refused after the connections
    /// already cost one ends the run.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_LibreRefusesTheGraphOfTheNewSessionToo_EndsTheRunAfterOneNewSignIn(bool atConnections)
    {
        var signIns = new SignIns();
        var fixture = WithAnswers(
            signIns,
            token => RefusedUnless(!atConnections || token == "token-2", Connections),
            _ => RefusedUnless(false, OneReading));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AccessRefused);
        result.Errors.Should().ContainSingle().Which.Should().Contain("refused access to the data");
        signIns.Count.Should().Be(2);
    }

    /// <summary>The next run may sign in again: the limit is one new sign-in for each run.</summary>
    [Fact]
    public async Task SyncDataAsync_LibreEndsASessionInEachOfTwoRuns_EachRunSignsInAgain()
    {
        var signIns = new SignIns();
        var ended = "token-1";
        var fixture = WithAnswers(
            signIns,
            token => RefusedUnless(token != ended, Connections),
            token => RefusedUnless(token != ended, OneReading));
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        var first = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        ended = "token-2";
        var second = await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        first.Success.Should().BeTrue(string.Join("; ", first.Errors));
        second.Success.Should().BeTrue(string.Join("; ", second.Errors));
        signIns.Count.Should().Be(3);
    }

    [Fact]
    public async Task SyncDataAsync_LibreEndedTheSessionAndRefusesTheSignIn_FailsWithTheSignInsReason()
    {
        var fixture = WithAnswers(
            new SignIns { Accepted = 1 },
            _ => RefusedUnless(false, Connections),
            _ => FakeHttpHandler.Json(OneReading));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInAccountLocked);
    }

    /// <summary>Only a 401 says that the session ended; any other failure keeps it.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task SyncDataAsync_TheConnectionsLookupFailsOtherwise_KeepsTheSession(HttpStatusCode status)
    {
        var signIns = new SignIns();
        var fixture = WithAnswers(signIns, _ => FakeHttpHandler.Status(status), _ => FakeHttpHandler.Json(OneReading));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        signIns.Count.Should().Be(1);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheConnectionsLookupIsFinallyRefused_FailsAndNamesTheRefusal()
    {
        const string reason = "Nocturne will not send requests to that address.";
        var logger = new Mock<ILogger<LibreConnectorService>>();
        var fixture = new ServiceFixture(
            connectionsFault: new OutboundRefusedException(reason, isFinal: true),
            graphJson: "{\"data\":{\"graphData\":[]}}",
            logger: logger.Object);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(reason);
        logger.Invocations.Select(i => LoggedState.Text(i.Arguments[2]))
            .Should().Contain(m => m.Contains("The connections lookup was not sent"));
        logger.Invocations.Any(i => i.Arguments[0] is LogLevel.Error && i.Arguments[3] is Exception)
            .Should().BeFalse("a refusal is not logged with a stack trace");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, ConnectorSyncReason.RateLimited)]
    [InlineData(HttpStatusCode.NotFound, ConnectorSyncReason.FetchFailed)]
    public async Task SyncDataAsync_WhenTheConnectionsLookupFails_NamesItsCause(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        var fixture = new ServiceFixture(connectionsStatus: status);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(expected);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheConnectionsLookupGetsNoAnswer_SaysSo()
    {
        var fixture = new ServiceFixture(
            connectionsFault: new HttpRequestException(HttpRequestError.ConnectionError));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);
    }

    private const string Newest = "{\"factoryTimestamp\":\"1/1/2024 12:10:00 AM\",\"valueInMgPerDl\":54,\"trendArrow\":1}";
    private const string Past = "{\"factoryTimestamp\":\"1/1/2024 12:05:00 AM\",\"valueInMgPerDl\":70,\"trendArrow\":0}";

    /// <summary>
    /// LibreLinkUp gives the newest reading apart from the graph, and either can be missing: a sensor
    /// just started has no graph yet. The other is stored all the same.
    /// </summary>
    [Theory]
    [InlineData("\"glucoseMeasurement\":" + Newest, ",\"graphData\":[]", new[] { 54d })]
    [InlineData("\"glucoseMeasurement\":" + Newest, ",\"graphData\":null", new[] { 54d })]
    [InlineData("\"glucoseMeasurement\":" + Newest, "", new[] { 54d })]
    [InlineData("\"glucoseMeasurement\":null", ",\"graphData\":[" + Past + "]", new[] { 70d })]
    [InlineData("", ",\"graphData\":[" + Past + "]", new[] { 70d })]
    [InlineData("\"glucoseMeasurement\":null", ",\"graphData\":[]", new double[0])]
    [InlineData("", "", new double[0])]
    public async Task SyncDataAsync_TheNewestReadingOrTheGraphIsMissing_StoresTheOther(
        string newest, string graph, double[] expected)
    {
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: "{\"data\":{\"connection\":{" + newest + "}" + graph + "}}",
            clock: new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero)));
        List<SensorGlucose> published = [];
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published.AddRange(records))
            .ReturnsAsync(true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(expected.Length);
        published.Select(sg => sg.Mgdl).Should().Equal(expected);
        if (expected is [54d])
            published.Single().Direction.Should().Be(GlucoseDirection.SingleDown);
    }

    /// <summary>The graph can hold the newest reading too, without a trend. It is stored once, with the trend.</summary>
    [Fact]
    public async Task SyncDataAsync_TheGraphHoldsTheNewestReading_StoresItOnceWithItsTrend()
    {
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":" + Newest + "},\"graphData\":["
                       + Newest.Replace("\"trendArrow\":1", "\"trendArrow\":0") + "]}}",
            clock: new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero)));
        List<SensorGlucose> published = [];
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published.AddRange(records))
            .ReturnsAsync(true);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        published.Should().ContainSingle().Which.Direction.Should().Be(GlucoseDirection.SingleDown);
    }

    /// <summary>
    /// A scheduled run with glucose and device events switched off has nothing to fetch, so it
    /// succeeds, publishes nothing and reads no resume point.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_GlucoseAndDeviceEventsOff_SucceedsWithoutAResumePoint()
    {
        var fixture = new ServiceFixture();
        fixture.Config.SyncGlucose = false;
        fixture.Config.SyncDeviceEvents = false;

        var result = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        fixture.Glucose.Verify(
            g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
        fixture.Glucose.Verify(
            g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A null in the vendor's array is one malformed record. It is dropped before mapping, so the
    /// readings beside it still publish and the run stays green.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_NullMeasurementInGraphData_PublishesItsSiblings()
    {
        var fixture = new ServiceFixture(
            connectionsJson: "{\"data\":[null,{\"patientId\":\"p1\",\"firstName\":\"A\",\"lastName\":\"B\"}]}",
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"1/1/2024 12:10:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3}},"
                       + "\"graphData\":[null,{\"factoryTimestamp\":\"1/1/2024 12:05:00 AM\",\"valueInMgPerDl\":105,\"trendArrow\":3}]}}",
            clock: new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero)));
        IEnumerable<SensorGlucose>? published = null;
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published = records.ToList())
            .ReturnsAsync(true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        published.Should().NotBeNull().And.HaveCount(2, "the graph reading and the latest one both survive");
        published!.Select(sg => sg.Mgdl).Should().BeEquivalentTo([105.0, 110.0]);
    }

    /// <summary>
    /// A caller who cancels has to stop the request in flight and see the cancellation, rather than
    /// wait out LibreLinkUp's answer and have the run reported as failed.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_CallerCancelsDuringTheFetch_AbortsTheRequest()
    {
        using var caller = new CancellationTokenSource();
        var requestAborted = false;
        var fixture = new ServiceFixture(
            connectionsJson: "{\"data\":[{\"patientId\":\"p1\",\"firstName\":\"A\",\"lastName\":\"B\"}]}",
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"1/1/2024 12:10:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3}},"
                       + "\"graphData\":[]}}",
            onGraph: async requestToken =>
            {
                await caller.CancelAsync();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), requestToken);
                }
                catch (OperationCanceledException)
                {
                    requestAborted = true;
                    throw;
                }
            });

        await FluentActions.Awaiting(() => fixture.Service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, caller.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        requestAborted.Should().BeTrue("the caller's token has to reach the graph request");
    }

    private const string Connections = "{\"data\":[{\"patientId\":\"p1\",\"firstName\":\"A\",\"lastName\":\"B\"}]}";

    private static string GraphWithSensor(string sensorJson) =>
        "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
        + "{\"factoryTimestamp\":\"2024-01-01T00:00:00.000Z\",\"valueInMgPerDl\":0,\"trendArrow\":0},"
        + "\"sensor\":" + sensorJson + "},\"graphData\":[]}}";

    /// <summary>
    /// LibreLinkUp names the sensor it is reading and when it was activated, so its start is
    /// recorded rather than left to inference, even on a sync with no new readings.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_PublishesTheCurrentSensorsStart()
    {
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: GraphWithSensor("{\"deviceId\":\"d1\",\"sn\":\"0M0001ABCD\",\"a\":1760000000,\"w\":60,\"pt\":4}"));
        List<DeviceEvent> published = [];
        fixture.Publisher
            .Setup(p => p.Treatments.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DateTime.UtcNow.AddDays(-1));
        fixture.Publisher
            .Setup(p => p.Device.PublishDeviceEventsAsync(
                It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<DeviceEvent> records, string _, WriteOrigin _, CancellationToken _) => published.AddRange(records))
            .ReturnsAsync(true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceEvents] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        published.Should().ContainSingle().Which.Should().Match<DeviceEvent>(e =>
            e.EventType == DeviceEventType.SensorStart
            && e.Timestamp == DateTimeOffset.FromUnixTimeSeconds(1760000000).UtcDateTime
            && e.SyncIdentifier == "libre_sensor_0M0001ABCD"
            && e.Device!.Contains("0M0001ABCD"));
    }

    [Fact]
    public async Task SyncDataAsync_SecondSyncOfTheSameGraph_StoresNoNewRow()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"3/1/2026 11:55:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3},"
                       + "\"sensor\":{\"deviceId\":\"d1\",\"sn\":\"0M0001ABCD\",\"a\":1772359200,\"w\":60,\"pt\":4}},"
                       + "\"graphData\":[{\"factoryTimestamp\":\"3/1/2026 11:50:00 AM\",\"valueInMgPerDl\":105,\"trendArrow\":3}]}}",
            publisher: store,
            clock: clock);
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceEvents] };

        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        stored.Select(k => k.Type).Should().Contain(nameof(SensorGlucose)).And.Contain(nameof(DeviceEvent));
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    /// <summary>The readings and the sensor start are stamped with the service clock.</summary>
    [Fact]
    public async Task SyncDataAsync_StampsReadingsAndSensorStartWithTheClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"3/1/2026 11:55:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3},"
                       + "\"sensor\":{\"deviceId\":\"d1\",\"sn\":\"0M0001ABCD\",\"a\":1760000000,\"w\":60,\"pt\":4}},"
                       + "\"graphData\":[{\"factoryTimestamp\":\"3/1/2026 11:50:00 AM\",\"valueInMgPerDl\":105,\"trendArrow\":3}]}}",
            clock: clock);
        List<SensorGlucose> glucose = [];
        List<DeviceEvent> starts = [];
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => glucose.AddRange(records))
            .ReturnsAsync(true);
        fixture.Publisher
            .Setup(p => p.Treatments.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(clock.GetUtcNow().UtcDateTime.AddDays(-1));
        fixture.Publisher
            .Setup(p => p.Device.PublishDeviceEventsAsync(
                It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<DeviceEvent> records, string _, WriteOrigin _, CancellationToken _) => starts.AddRange(records))
            .ReturnsAsync(true);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceEvents] }, fixture.Config, CancellationToken.None);

        var now = clock.GetUtcNow().UtcDateTime;
        glucose.Should().HaveCount(2).And.OnlyContain(sg => sg.CreatedAt == now && sg.ModifiedAt == now);
        starts.Should().ContainSingle().Which.CreatedAt.Should().Be(now);
    }

    /// <summary>The graph is all LibreLinkUp serves, so a window naming no lower bound publishes all of it.</summary>
    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_PublishesTheWholeGraph(string shape)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"3/1/2026 11:55:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3},"
                       + "\"sensor\":null},"
                       + "\"graphData\":[{\"factoryTimestamp\":\"2/28/2026 11:40:00 PM\",\"valueInMgPerDl\":100,\"trendArrow\":3},"
                       + "{\"factoryTimestamp\":\"3/1/2026 11:52:00 AM\",\"valueInMgPerDl\":105,\"trendArrow\":3}]}}",
            clock: clock);
        fixture.Glucose.Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateTime(2026, 3, 1, 11, 50, 0, DateTimeKind.Utc));
        IEnumerable<SensorGlucose>? published = null;
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published = records.ToList())
            .ReturnsAsync(true);

        await fixture.Service.SyncDataAsync(
            NoLowerBound.Request(shape, clock.GetUtcNow().UtcDateTime, [SyncDataType.Glucose]),
            fixture.Config, CancellationToken.None);

        published!.Select(sg => sg.Mgdl).Should().BeEquivalentTo([100d, 105d, 110d]);
    }

    /// <summary>
    /// A sync a person starts later than the newest stored reading also publishes the readings of the graph
    /// between the two, which no scheduled sync would publish once the newer ones are stored.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASyncFromALaterTime_PublishesFromTheNewestStoredReading(bool withEnd)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"3/1/2026 11:55:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3},"
                       + "\"sensor\":null},"
                       + "\"graphData\":[{\"factoryTimestamp\":\"3/1/2026 05:40:00 AM\",\"valueInMgPerDl\":95,\"trendArrow\":3},"
                       + "{\"factoryTimestamp\":\"3/1/2026 08:00:00 AM\",\"valueInMgPerDl\":100,\"trendArrow\":3}]}}",
            clock: clock);
        fixture.Glucose.Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateTime(2026, 3, 1, 6, 0, 0, DateTimeKind.Utc));
        List<SensorGlucose> published = [];
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published.AddRange(records))
            .ReturnsAsync(true);

        var now = clock.GetUtcNow().UtcDateTime;
        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = now.AddHours(-1), To = withEnd ? now : null, DataTypes = [SyncDataType.Glucose] },
            fixture.Config, CancellationToken.None);

        published.Select(sg => sg.Mgdl).Should().BeEquivalentTo([100d, 110d]);
    }

    /// <summary>
    /// LibreLinkUp always answers with its whole graph, so a second scheduled run publishes only the
    /// readings after the first run's newest one, less the catch-up overlap.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncTwice_SecondRunPublishesOnlyFromTheFirstRunsNewestReading()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: "{\"data\":{\"connection\":{\"glucoseMeasurement\":"
                       + "{\"factoryTimestamp\":\"3/1/2026 11:55:00 AM\",\"valueInMgPerDl\":110,\"trendArrow\":3},"
                       + "\"sensor\":null},"
                       + "\"graphData\":[{\"factoryTimestamp\":\"3/1/2026 11:40:00 AM\",\"valueInMgPerDl\":100,\"trendArrow\":3},"
                       + "{\"factoryTimestamp\":\"3/1/2026 11:52:00 AM\",\"valueInMgPerDl\":105,\"trendArrow\":3}]}}",
            clock: clock);
        DateTime? newest = null;
        var runs = new List<List<SensorGlucose>>();
        fixture.Glucose.Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => newest);
        fixture.Glucose.Setup(g => g.GetHeldSensorGlucoseTimesAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [.. runs.SelectMany(run => run).Select(reading => reading.Timestamp)]);
        fixture.Glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>((records, _, _, _) =>
            {
                runs.Add(records.ToList());
                newest = DateTimeOffset.FromUnixTimeMilliseconds(records.Max(r => r.Mills)).UtcDateTime;
            })
            .ReturnsAsync(true);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        runs.Should().HaveCount(2);
        runs[0].Should().HaveCount(3);
        runs[1].Select(sg => sg.Mgdl).Should().BeEquivalentTo([105d, 110d],
            "the 11:40 reading is older than the first run's newest less five minutes, and is held");
    }

    private static string ReadingAt(string time, int value) =>
        $$"""{"factoryTimestamp":"3/1/2026 {{time}}","valueInMgPerDl":{{value}},"trendArrow":3}""";

    private static string GraphWith(string newest, params IEnumerable<string> past) =>
        $$$"""{"data":{"connection":{"glucoseMeasurement":{{{newest}}},"sensor":null},"graphData":[{{{string.Join(',', past)}}}]}}""";

    /// <summary>The state of a site that has read <paramref name="patientId"/> for a month.</summary>
    private static InMemoryConnectorStateStore Following(string patientId) => new()
    {
        Vendor =
        {
            [AccountRead.VendorStateKey] = JsonSerializer.SerializeToNode(new AccountRead(
                HashUtils.Sha256Hex(patientId), new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)))!,
        },
    };

    private static IEnumerable<double> ValuesIn(StoringConnectorPublisher store) =>
        store.Stored.Values.Cast<SensorGlucose>().OrderBy(reading => reading.Timestamp).Select(reading => reading.Mgdl);

    /// <summary>
    /// The settings name another person of the same account. That person's graph fills no gap in what is stored of the
    /// person before, and fills its own gaps from then on.
    /// </summary>
    [Fact]
    public async Task AnotherFollowedPerson_FillsNoGapFromBeforeTheChange()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new StoringConnectorPublisher(Following("patient-1"));
        var followed = "{\"data\":[" + One + "," + Two + "]}";
        var before = new ServiceFixture(
            connectionsJson: followed, graphOf: _ => GraphWith(ReadingAt("11:55:00 AM", 110), ReadingAt("9:55:00 AM", 90)),
            clock: clock, publisher: store, patientId: "patient-1");
        (await before.Service.SyncDataAsync(before.Config, CancellationToken.None)).Success.Should().BeTrue();
        store.Watermark = new DateTime(2026, 3, 1, 11, 55, 0, DateTimeKind.Utc);

        clock.Advance(TimeSpan.FromMinutes(5));
        var graph = GraphWith(ReadingAt("12:04:00 PM", 204), ReadingAt("10:30:00 AM", 201), ReadingAt("11:00:00 AM", 202));
        var after = new ServiceFixture(
            connectionsJson: followed, graphOf: _ => graph, clock: clock, publisher: store, patientId: "patient-2");
        (await after.Service.SyncDataAsync(after.Config, CancellationToken.None)).Success.Should().BeTrue();
        ValuesIn(store).Should().Equal(90d, 110d, 204d);

        clock.Advance(TimeSpan.FromHours(1));
        store.Watermark = new DateTime(2026, 3, 1, 13, 0, 0, DateTimeKind.Utc);
        graph = GraphWith(ReadingAt("1:04:00 PM", 206), ReadingAt("11:00:00 AM", 202), ReadingAt("12:30:00 PM", 205));
        (await after.Service.SyncDataAsync(after.Config, CancellationToken.None)).Success.Should().BeTrue();
        ValuesIn(store).Should().Equal(90d, 110d, 204d, 205d, 206d);
    }

    /// <summary>Nothing says yet whose the stored readings are, so the first run only records the person.</summary>
    [Fact]
    public async Task TheFirstRunThatRecordsThePerson_FillsNoGap()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new StoringConnectorPublisher { Watermark = new DateTime(2026, 3, 1, 11, 50, 0, DateTimeKind.Utc) };
        var fixture = new ServiceFixture(
            connectionsJson: Connections, graphOf: _ => GraphWith(ReadingAt("11:55:00 AM", 110), ReadingAt("10:30:00 AM", 52)),
            clock: clock, publisher: store);

        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeTrue();

        ValuesIn(store).Should().Equal(110d);
    }

    /// <summary>
    /// The phone fills a gap after the signal returns, behind a reading that is stored already. Every answer holds the
    /// whole graph, so the next scheduled run stores them, and no second reading beside a stored one.
    /// </summary>
    [Fact]
    public async Task ReadingsThatReachTheGraphBehindANewerOne_AreStoredByTheNextScheduledRun()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new StoringConnectorPublisher(Following("p1"));
        var graph = GraphWith(ReadingAt("11:55:00 AM", 110), ReadingAt("9:55:00 AM", 90));
        var fixture = new ServiceFixture(connectionsJson: Connections, graphOf: _ => graph, clock: clock, publisher: store);
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        store.Watermark = new DateTime(2026, 3, 1, 11, 55, 0, DateTimeKind.Utc);

        graph = GraphWith(
            ReadingAt("11:55:00 AM", 110),
            ReadingAt("9:58:00 AM", 91), ReadingAt("10:30:00 AM", 52), ReadingAt("11:00:00 AM", 60), ReadingAt("11:45:00 AM", 105));
        (await fixture.Service.SyncDataAsync(
            new SyncRequest { From = clock.GetUtcNow().UtcDateTime.AddMinutes(-10), To = clock.GetUtcNow().UtcDateTime },
            fixture.Config, CancellationToken.None)).Success.Should().BeTrue();
        store.Stored.Values.Cast<SensorGlucose>().Should().HaveCount(2, "a range is answered as asked");

        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeTrue();

        store.Stored.Values.Cast<SensorGlucose>().Select(reading => reading.Mgdl)
            .Should().BeEquivalentTo([90d, 110d, 52d, 60d, 105d]);
    }

    /// <summary>
    /// Only the latest reading carries an arrow. When the graph already holds that reading, it takes
    /// the arrow and does not come twice.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_TheLatestReadingIsAlsoInTheGraph_IsStoredOnceWithItsArrow()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            connectionsJson: Connections,
            graphJson: """
                {"data":{"connection":{"glucoseMeasurement":
                    {"FactoryTimestamp":"1/14/2026 11:55:00 AM","ValueInMgPerDl":110,"TrendArrow":1}},
                 "graphData":[
                    {"FactoryTimestamp":"1/14/2026 11:45:00 AM","ValueInMgPerDl":39},
                    {"FactoryTimestamp":"1/14/2026 11:50:00 AM","ValueInMgPerDl":0},
                    {"FactoryTimestamp":"1/14/2026 11:55:00 AM","ValueInMgPerDl":110}]}}
                """,
            publisher: store,
            clock: new FakeTimeProvider(new DateTimeOffset(2026, 1, 14, 12, 0, 0, TimeSpan.Zero)));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.ItemsSynced[SyncDataType.Glucose].Should().Be(2);
        store.Stored.Values.OfType<SensorGlucose>().OrderBy(sg => sg.Mills).Select(sg => (sg.Mgdl, sg.Direction))
            .Should().Equal((39, GlucoseDirection.NotComputable), (110, GlucoseDirection.SingleDown));
    }

    [Fact]
    public async Task SyncDataAsync_TheGraphIsBusyOnce_AsksAgain()
    {
        var fixture = new ServiceFixture(connectionsJson: Connections, graphAnswers:
        [
            FakeHttpHandler.Json("{}", HttpStatusCode.ServiceUnavailable),
            FakeHttpHandler.Json(GraphWithSensor("null")),
        ]);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, SyncDataType.Glucose)]
    [InlineData(HttpStatusCode.NotFound, SyncDataType.DeviceEvents)]
    public async Task SyncDataAsync_TheGraphKeepsFailing_IsAFailedRunForEitherType(HttpStatusCode status, SyncDataType type)
    {
        var fixture = new ServiceFixture(
            connectionsJson: Connections, graphAnswers: [FakeHttpHandler.Status(status)]);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [type] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"sn\":\"\",\"a\":1760000000}")]
    [InlineData("{\"sn\":\"0M0001ABCD\",\"a\":0}")]
    public async Task SyncDataAsync_WithNoActivatedSensor_PublishesNoStart(string sensorJson)
    {
        var store = new StoringConnectorPublisher();
        var fixture = new ServiceFixture(
            connectionsJson: Connections, graphJson: GraphWithSensor(sensorJson), publisher: store);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceEvents] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        store.Stored.Should().BeEmpty();
    }

    private const string One = "{\"patientId\":\"patient-1\",\"firstName\":\"A\",\"lastName\":\"B\"}";
    private const string Two = "{\"patientId\":\"patient-2\",\"firstName\":\"C\",\"lastName\":\"D\"}";

    private static string GraphOf(int mgdl) =>
        "{\"data\":{\"connection\":{\"glucoseMeasurement\":{\"factoryTimestamp\":\"1/1/2024 12:10:00 AM\",\"valueInMgPerDl\":"
        + mgdl + ",\"trendArrow\":3}},\"graphData\":[]}}";

    /// <summary>
    /// Each person's graph holds another value, so a stored value names the person it came from. Only the
    /// configured person or the only one followed is read.
    /// </summary>
    [Theory]
    [InlineData("patient-2", new[] { One, Two }, 102, null)]
    [InlineData("patient-1", new[] { One, Two }, 101, null)]
    [InlineData(" PATIENT-2 ", new[] { One, Two }, 102, null)]
    [InlineData("", new[] { One }, 101, null)]
    [InlineData("  ", new[] { One }, 101, null)]
    [InlineData("patient-3", new[] { One, Two }, null, ConnectorSyncReason.PatientNotFound)]
    [InlineData("patient-3", new[] { One }, null, ConnectorSyncReason.PatientNotFound)]
    [InlineData("patient-3", new string[0], null, ConnectorSyncReason.PatientNotFound)]
    [InlineData("", new[] { One, Two }, null, ConnectorSyncReason.PatientNotChosen)]
    [InlineData("  ", new[] { Two, One }, null, ConnectorSyncReason.PatientNotChosen)]
    [InlineData("", new string[0], null, ConnectorSyncReason.FetchFailed)]
    public async Task SyncDataAsync_ReadsOnlyTheConfiguredOrTheOnlyPerson(
        string patientId, string[] followed, int? stored, ConnectorSyncReason? reason)
    {
        var store = new StoringConnectorPublisher();
        var logger = new Mock<ILogger<LibreConnectorService>>();
        var fixture = new ServiceFixture(
            logger: logger.Object,
            connectionsJson: "{\"data\":[" + string.Join(",", followed) + "]}",
            graphOf: person => GraphOf(person == "patient-1" ? 101 : 102),
            publisher: store,
            clock: new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero)));
        fixture.Config.PatientId = patientId;

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose, SyncDataType.DeviceEvents] }, fixture.Config, CancellationToken.None);

        result.Success.Should().Be(reason is null, string.Join("; ", result.Errors));
        result.Reason.Should().Be(reason);
        store.Stored.Values.OfType<SensorGlucose>().Select(sg => sg.Mgdl)
            .Should().Equal(stored is { } value ? [(double)value] : []);
        if (reason is not null)
            store.Stored.Should().BeEmpty();
        foreach (var (id, name) in (reason is null ? [] : followed)
                     .Select(person => person == One ? ("patient-1", "A B") : ("patient-2", "C D")))
        {
            result.Errors.Should().ContainSingle().Which.Should().Contain(id).And.NotContain(name);
            logger.Invocations.Select(i => LoggedState.Text(i.Arguments[2]))
                .Should().NotContain(line => line.Contains(name));
        }
    }

    /// <summary>
    /// The session ends between the choice of the person and the read of the graph, and the person is gone
    /// from the list the new session gets.
    /// </summary>
    [Theory]
    [InlineData("patient-1", ConnectorSyncReason.PatientNotFound)]
    [InlineData("", ConnectorSyncReason.PatientNotChosen)]
    public async Task SyncDataAsync_ThePersonIsGoneAfterANewSignIn_StoresNothing(string patientId, ConnectorSyncReason reason)
    {
        var store = new StoringConnectorPublisher();
        var graphs = 0;
        var fixture = new ServiceFixture(
            connectionsAnswers:
            [
                FakeHttpHandler.Json("{\"data\":[" + One + "]}"),
                FakeHttpHandler.Json(patientId.Length > 0 ? "{\"data\":[" + Two + "]}" : "{\"data\":[" + One + "," + Two + "]}"),
            ],
            graphOf: _ => graphs++ == 0 ? null : GraphOf(101),
            publisher: store,
            clock: new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero)));
        fixture.Config.PatientId = patientId;

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(reason);
        store.Stored.Should().BeEmpty();
        graphs.Should().Be(1);
    }

    /// <summary>An answer without a list says nothing about whom the account follows.</summary>
    [Fact]
    public async Task SyncDataAsync_TheAnswerHoldsNoList_DoesNotBlameThePatientId()
    {
        var fixture = new ServiceFixture(connectionsJson: "{\"status\":4,\"data\":null}");
        fixture.Config.PatientId = "patient-1";

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
    }

    /// <summary>A list that did not answer after a new sign-in confirms nobody, so nobody is read.</summary>
    [Fact]
    public async Task SyncDataAsync_TheListFailsAfterANewSignIn_NamesItsCauseAndStoresNothing()
    {
        var store = new StoringConnectorPublisher();
        var graphs = 0;
        var fixture = new ServiceFixture(
            connectionsAnswers:
            [
                FakeHttpHandler.Json("{\"data\":[" + One + "]}"),
                FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable),
            ],
            graphOf: _ => graphs++ == 0 ? null : GraphOf(101),
            publisher: store,
            clock: new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 1, 0, 0, TimeSpan.Zero)));

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
        store.Stored.Should().BeEmpty();
    }

    /// <summary>The LibreLinkUp logins of one test: the first <see cref="Accepted"/> each issue a new token.</summary>
    private sealed class SignIns
    {
        public int Accepted { get; init; } = int.MaxValue;

        public int Count { get; set; }
    }

    private sealed class FakeLibreAuthTokenProvider(SignIns signIns) : LibreLinkAuthTokenProvider(
        new HttpClient(),
        new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<LibreLinkUpConnectorConfiguration>(null, null, null),
        ResolvedTenant.Accessor(),
        NullLogger<LibreLinkAuthTokenProvider>.Instance,
        Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            LibreLinkUpConnectorConfiguration config, CancellationToken cancellationToken)
        {
            if (++signIns.Count <= signIns.Accepted)
                return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                    ($"token-{signIns.Count}", DateTime.UtcNow.AddHours(24), null));

            RecordSignInRefused(ConnectorSyncReason.SignInAccountLocked);
            return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                (null, DateTime.MinValue, null));
        }
    }

    private const string TwoConnections =
        """{"data":[{"patientId":"p1","firstName":"Ann","lastName":"Lee"},{"patientId":"p2","firstName":"Bo","lastName":"Lee"}]}""";

    private const string NamesakeConnections =
        """{"data":[{"patientId":"p1","firstName":"Ann","lastName":"Lee"},{"patientId":"p2","firstName":"Ann","lastName":"Lee"}]}""";

    [Theory]
    [InlineData(Connections, "p2", ConnectorSyncReason.PatientNotFound)]
    [InlineData(TwoConnections, "p3", ConnectorSyncReason.PatientNotFound)]
    [InlineData("""{"data":[]}""", "p1", ConnectorSyncReason.PatientNotFound)]
    [InlineData(TwoConnections, "", ConnectorSyncReason.PatientNotChosen)]
    [InlineData(TwoConnections, " ", ConnectorSyncReason.PatientNotChosen)]
    [InlineData(NamesakeConnections, "Ann Lee", ConnectorSyncReason.PatientNotChosen)]
    public async Task SyncDataAsync_NoOnePersonIsNamed_AsksForNoGraphAndSaysWhy(
        string connections, string patientId, ConnectorSyncReason expected)
    {
        var fixture = new ServiceFixture(
            connectionsJson: connections, graphJson: GraphWithSensor("null"), patientId: patientId);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(expected);
        fixture.Handler.CallsTo("/graph").Should().Be(0);
    }

    [Theory]
    [InlineData(Connections, "", "p1")]
    [InlineData(TwoConnections, "p2", "p2")]
    [InlineData(TwoConnections, " P2 ", "p2")]
    [InlineData(TwoConnections, "bo lee", "p2")]
    [InlineData("""{"data":[{"patientId":"p1","firstName":"A","lastName":"B"},{"patientId":"p1","firstName":"A","lastName":"B"}]}""", "", "p1")]
    public async Task SyncDataAsync_OnePersonIsNamed_AsksForTheirGraph(string connections, string patientId, string asked)
    {
        var fixture = new ServiceFixture(
            connectionsJson: connections, graphJson: GraphWithSensor("null"), patientId: patientId);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        fixture.Handler.Requests.Where(r => r.Url.Contains("/graph"))
            .Should().ContainSingle().Which.Url.Should().Contain($"/{asked}/");
    }

    private sealed class ServiceFixture
    {
        public LibreConnectorService Service { get; }
        public LibreLinkUpConnectorConfiguration Config { get; }
        public Mock<IConnectorPublisher> Publisher { get; }
        public Mock<IGlucosePublisher> Glucose { get; } = new();
        public FakeHttpHandler Handler { get; } = new();

        public ServiceFixture(
            SignIns? signIns = null,
            string? connectionsJson = null,
            HttpResponseMessage[]? connectionsAnswers = null,
            string? graphJson = null,
            Func<string, string?>? graphOf = null,
            HttpResponseMessage[]? graphAnswers = null,
            Exception? connectionsFault = null,
            HttpStatusCode? connectionsStatus = null,
            Func<CancellationToken, Task>? onGraph = null,
            TimeProvider? clock = null,
            IConnectorPublisher? publisher = null,
            ILogger<LibreConnectorService>? logger = null,
            string patientId = "")
        {
            Config = new LibreLinkUpConnectorConfiguration
            {
                Username = "test@example.com",
                Password = "test-password",
                PatientId = patientId,
            };

            var handler = Handler;
            if (graphAnswers != null)
                handler.On("/graph", graphAnswers);
            if (graphOf != null)
                handler.On("/graph", request =>
                    graphOf(request.RequestUri!.Segments[^2].TrimEnd('/')) is { } graph
                        ? FakeHttpHandler.Json(graph)
                        : FakeHttpHandler.Status(HttpStatusCode.Unauthorized));
            if (connectionsAnswers != null)
                handler.On(LibreLinkUpConstants.ApiPaths.Connections, connectionsAnswers);
            if (graphJson != null || onGraph != null)
                handler.OnAsync("/graph", async (_, cancellationToken) =>
                {
                    if (onGraph != null)
                        await onGraph(cancellationToken);
                    return graphJson != null
                        ? FakeHttpHandler.Json(graphJson)
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                });
            if (connectionsJson != null)
                handler.On(LibreLinkUpConstants.ApiPaths.Connections, FakeHttpHandler.Json(connectionsJson));
            if (connectionsStatus is { } status)
                handler.On(LibreLinkUpConstants.ApiPaths.Connections, _ => FakeHttpHandler.Status(status));
            if (connectionsFault != null)
                handler.On(LibreLinkUpConstants.ApiPaths.Connections, _ => throw connectionsFault);

            var httpClient = new HttpClient(handler)
            {
                BaseAddress = new Uri("https://api-eu.libreview.io")
            };

            Publisher = new Mock<IConnectorPublisher>();
            Publisher.Setup(p => p.IsAvailable).Returns(true);
            Publisher.Setup(p => p.Glucose).Returns(Glucose.Object);

            var tokenProvider = new FakeLibreAuthTokenProvider(signIns ?? new SignIns());

            Service = new LibreConnectorService(
                httpClient,
                new ConnectorServerResolver<LibreLinkUpConnectorConfiguration>(null, null, null),
                logger ?? NullLogger<LibreConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                tokenProvider,
                clock ?? TimeProvider.System,
                publisher ?? Publisher.Object);
        }
    }
}
