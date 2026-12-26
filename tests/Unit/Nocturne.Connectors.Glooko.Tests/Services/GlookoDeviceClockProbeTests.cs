using System.Globalization;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// The per-sync device-clock probe, driven through <see cref="GlookoConnectorService.SyncDataAsync"/>:
/// which requests it makes, which evidence it records, and when it records none.
/// </summary>
public class GlookoDeviceClockProbeTests
{
    private const string EgvsPath = "/api/v2/cgm/egvs";
    private const string UsersPath = "/api/v2/users";
    private const string BolusesPath = "/api/v2/pumps/normal_boluses";

    private static readonly DateTimeOffset Instant = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Probe_ReadsEgvsFromARealUtcWindow(bool ssv2)
    {
        var rig = new Rig(Route(egvs: EgvPage(Instant.UtcDateTime.AddHours(-1))));

        await rig.SyncAsync(ssv2);

        ParseCursor(rig.Handler.FirstUpdatedAtOf(EgvsPath)).Should().Be(Instant.UtcDateTime.AddHours(-48));
        rig.RecordedObservations().Should().Contain(o =>
            o.Source == DeviceClockObservationSource.UploadBatch && o.SampleCount == 3);
    }

    [Fact]
    public async Task Probe_WhenARequestIsFinallyRefused_TheRunNamesTheRefusal()
    {
        const string reason = "Nocturne will not send requests to that address.";
        var egvs = Route(egvs: EgvPage(Instant.UtcDateTime.AddHours(-1)));
        var rig = new Rig(path => path.Contains(UsersPath)
            ? throw new OutboundRefusedException(reason, isFinal: true)
            : egvs(path));

        var result = await rig.SyncAsync(ssv2: true);

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(reason);
        rig.Logger.Invocations.Select(i => LoggedState.Text(i.Arguments[2]))
            .Should().Contain(m => m.Contains("A Glooko request was not sent"));
    }

    [Fact]
    public async Task BatchSync_WhenAFinalRefusalEscapesEveryFetch_NamesItAndLogsNoStackTrace()
    {
        const string reason = "Nocturne will not send requests to that address.";
        var rig = new Rig(Route(egvs: EgvPage(Instant.UtcDateTime.AddHours(-1))));
        rig.Publisher.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OutboundRefusedException(reason, isFinal: true));

        var result = await rig.SyncAsync(ssv2: true);

        result.Success.Should().BeFalse();
        result.Message.Should().Be(reason);
        rig.Logger.Invocations.Any(i => i.Arguments[0] is LogLevel.Error && i.Arguments[3] is Exception)
            .Should().BeFalse("a refusal is not logged with a stack trace");
    }

    [Fact]
    public async Task Probe_AfterAFailure_NextRunRereadsTheWindow()
    {
        var failBoluses = true;
        var rig = new Rig(path =>
            failBoluses && path.Contains("/api/v2/pumps/normal_boluses")
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : Route(egvs: EgvPage(Instant.UtcDateTime.AddHours(-1)))(path));

        await rig.SyncAsync(ssv2: true);
        rig.RecordedObservations().Should().NotContain(o => o.Source == DeviceClockObservationSource.UploadBatch);

        failBoluses = false;
        await rig.SyncAsync(ssv2: true);

        rig.RecordedObservations().Should().Contain(o => o.Source == DeviceClockObservationSource.UploadBatch,
            "each run reads its own window, so a failed run loses nothing");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionAccountThatIsNotThePatient_RecordsNoEvidence(bool ssv2)
    {
        var rig = new Rig(Route(
            egvs: EgvPage(Instant.UtcDateTime.AddHours(-1)),
            usersCode: "someone-elses-code"));

        await rig.SyncAsync(ssv2);

        rig.DeviceClock.Verify(s => s.RecordObservationsAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyList<DeviceClockObservation>>(),
            It.IsAny<double?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Probe_WithNoStoredEvidence_ScansBolusesFromTheRetentionWindowStart()
    {
        var rig = new Rig(Route(egvs: EgvPage(Instant.UtcDateTime.AddHours(-1))), hasStoredEvidence: false);

        await rig.SyncAsync(ssv2: true);

        rig.Handler.UpdatedAtCursorsOf(BolusesPath).Select(ParseCursor).Should()
            .Contain(Instant.UtcDateTime.AddDays(-IDeviceClockService.RetentionDays));
    }

    /// <summary>A bulk upload gives its boluses one update time, so only the guid tells the pages apart. The clock is 3 hours ahead.</summary>
    [Fact]
    public async Task Probe_WithNoStoredEvidence_ReadsOneUploadOverAllItsPages()
    {
        static string Page(string clinical, string guid, bool last) =>
            $"{{\"normalBoluses\":[{{\"pumpTimestamp\":\"2026-01-10T{clinical}:00.000Z\",\"syncTimestamp\":\"2026-01-10T08:00:00.000Z\",\"insulinDelivered\":4}}],"
            + $"\"lastPage\":{(last ? "true" : "false")},\"lastUpdatedAt\":\"2026-01-10T08:00:00.000Z\",\"lastGuid\":\"{guid}\"}}";
        var others = Route(egvs: EgvPage(Instant.UtcDateTime.AddHours(-1)));
        var rig = new Rig(
            path => !path.Contains(BolusesPath) ? others(path)
                : path.Contains("lastGuid=g1") ? Json(Page("07:00", "g2", last: false))
                : path.Contains("lastGuid=g2") ? Json(Page("03:00", "g3", last: true))
                : Json(Page("11:00", "g1", last: false)),
            hasStoredEvidence: false);

        await rig.SyncAsync(ssv2: true);

        rig.RecordedObservations().Should().ContainSingle(o => o.SampleCount == 3 && o.OffsetMinutes == 180);
        rig.DeviceClock.Verify(s => s.GetObservationsAsync("glooko", It.IsAny<CancellationToken>()), Times.Once,
            "stored evidence is kept under that id");
    }

    private static DateTime ParseCursor(string cursor) =>
        DateTime.Parse(cursor, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static Func<string, HttpResponseMessage> Route(string egvs, string? usersCode = null) => path =>
    {
        if (path.Contains(UsersPath))
            return Json(
                $"{{\"users\":[{{\"guid\":\"u1\",\"glookoCode\":\"{usersCode ?? GlookoSyncHarness.PatientCode}\"}}],\"lastPage\":true}}");
        if (path.Contains(EgvsPath))
            return Json(egvs);
        return Json("{\"lastPage\":true}");
    };

    private static string EgvPage(DateTime uploadedAtUtc)
    {
        var sync = uploadedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var records = string.Join(",", Enumerable.Range(0, 3).Select(i =>
        {
            var clinical = uploadedAtUtc.AddMinutes(-5 * i).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            return $"{{\"displayTime\":\"{clinical}\",\"syncTimestamp\":\"{sync}\",\"glucoseValue\":10000,"
                   + $"\"guid\":\"e{i}\",\"calculated\":false,\"softDeleted\":false}}";
        }));
        return $"{{\"egvs\":[{records}],\"lastPage\":true,\"lastUpdatedAt\":\"{sync}\",\"lastGuid\":\"e0\"}}";
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class Rig
    {
        public Rig(Func<string, HttpResponseMessage> route, bool hasStoredEvidence = true)
        {
            Handler = new CountingHandler(route);
            DeviceClock
                .Setup(s => s.RecordObservationsAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlyList<DeviceClockObservation>>(),
                    It.IsAny<double?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            DeviceClock
                .Setup(s => s.GetObservationsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(hasStoredEvidence ? [new DeviceClockObservation()] : []);
            Timeline.Setup(s => s.GetTimelineAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            Publisher.Setup(p => p.IsAvailable).Returns(true);
            Publisher.Setup(p => p.Glucose.PublishSensorGlucoseAsync(
                    It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
        }

        public CountingHandler Handler { get; }
        public Mock<IDeviceClockService> DeviceClock { get; } = new();
        public Mock<ITimezoneTimelineService> Timeline { get; } = new();
        public Mock<IConnectorPublisher> Publisher { get; } = new();
        public Mock<ILogger<GlookoConnectorService>> Logger { get; } = new();

        public Task<SyncResult> SyncAsync(bool ssv2)
        {
            var config = new GlookoConnectorConfiguration
            {
                ConnectSource = ConnectSource.Glooko,
                Email = "user@example.com",
                Password = "secret",
                Server = GlookoConstants.RegionEU,
                UseSsv2Sync = ssv2,
                UseV3Api = false,
                SyncGlucose = true,
            };
            Publisher.SetupGet(p => p.State).Returns(new InMemoryConnectorStateStore());
            var service = new GlookoConnectorService(
                new HttpClient(Handler),
                new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
                Logger.Object,
                Mock.Of<IRetryDelayStrategy>(),
                new StaticGlookoTokenProvider(),
                new FakeTimeProvider(Instant),
                Publisher.Object,
                mealMatchLinker: null,
                timezoneTimelineService: Timeline.Object,
                deviceClockService: DeviceClock.Object,
                endpointPause: TimeSpan.Zero);

            return service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Glucose] }, config, CancellationToken.None);
        }

        public IReadOnlyList<DeviceClockObservation> RecordedObservations() =>
            DeviceClock.Invocations
                .Where(i => i.Method.Name == nameof(IDeviceClockService.RecordObservationsAsync))
                .SelectMany(i => (IReadOnlyList<DeviceClockObservation>)i.Arguments[1]!)
                .ToList();
    }

    private sealed class CountingHandler(Func<string, HttpResponseMessage> route) : HttpMessageHandler
    {
        private readonly List<string> _paths = [];

        public int RequestsTo(string endpoint) => _paths.Count(p => p.Contains(endpoint));

        public string FirstUpdatedAtOf(string endpoint) => UpdatedAtCursorsOf(endpoint).First();

        public IEnumerable<string> UpdatedAtCursorsOf(string endpoint)
        {
            const string marker = "lastUpdatedAt=";
            return _paths.Where(p => p.Contains(endpoint)).Select(path =>
            {
                var start = path.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
                var end = path.IndexOf('&', start);
                return Uri.UnescapeDataString(end < 0 ? path[start..] : path[start..end]);
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.PathAndQuery ?? string.Empty;
            _paths.Add(path);
            return Task.FromResult(route(path));
        }
    }
}
