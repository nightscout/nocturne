using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>A bad window of the pump log against the client the connector is run with, and against the time a scheduled run has.</summary>
public class TandemReadLimitsTests
{
    private const string Assignment = "assignment";
    private static readonly TandemPumpLogJson Logs = new(Assignment);
    private static readonly DateTimeOffset Now = new(2026, 5, 20, 15, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly StoringConnectorPublisher _store = new() { Watermark = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc) };
    private readonly Source _source = new();

    private async Task<SyncResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("tandem").ConfigureConnectorClient(null, addResilience: true).ConfigurePrimaryHttpMessageHandler(() => _source);
        await using var provider = services.BuildServiceProvider();
        var service = new TandemConnectorService(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("tandem"),
            new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
            NullLogger<TandemConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new Tokens(),
            _clock,
            _store);
        return await service.SyncDataAsync(
            new TandemConnectorConfiguration { Email = "email@example.com", Password = "password", Region = "US", TimeZoneId = "UTC" },
            cancellationToken);
    }

    private IEnumerable<DateTime> Readings => _store.Stored.Values.OfType<SensorGlucose>().Select(reading => reading.Timestamp.Date).Order();

    private TandemPosition Position => _store.State.VendorAsync("tconnectsync-connector", TandemPosition.StateKey(Assignment)).Result.Deserialize<TandemPosition>()!;

    [Fact]
    public async Task A_window_that_is_answered_503_does_not_open_the_circuit_for_the_ones_after_it()
    {
        _source.Meets = (window, _) => Task.FromResult(window == "2026-03-29" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);

        var result = await RunAsync();

        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
        Readings.Should().Equal(new DateTime(2026, 3, 5), new DateTime(2026, 5, 10));
        result.UnansweredDays.Should().Equal(new UnansweredDays(new DateOnly(2026, 3, 29), new DateOnly(2026, 4, 25)));
        Position.Unanswered!.Count.Should().Be(1);
    }

    [Theory]
    [InlineData("2026-03-29")]
    [InlineData("2026-03-01", "2026-03-29")]
    [InlineData("2026-01-01", "2026-02-26", "2026-04-23")]
    public async Task Windows_that_hang_leave_a_scheduled_run_the_time_to_store_what_it_read(params string[] hanging)
    {
        using var stopped = new CancellationTokenSource(ConnectorRunLimits.PerTenantSyncTimeout, _clock);
        if (hanging.Length == 3)
            _store.Watermark = _source.First = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _source.Meets = async (window, cancellationToken) =>
        {
            if (!hanging.Contains(window))
                return HttpStatusCode.OK;
            var never = Task.Delay(Timeout.Infinite, cancellationToken);
            for (var second = 0; second < 600 && !never.IsCompleted; second++)
                _clock.Advance(TimeSpan.FromSeconds(1));
            await never;
            return HttpStatusCode.OK;
        };

        var result = await RunAsync(stopped.Token);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);
        (_clock.GetUtcNow() - Now).Should().BeLessThan(ConnectorRunLimits.PerTenantSyncTimeout - TimeSpan.FromSeconds(20));
        if (hanging.Length == 1)
        {
            Readings.Should().Equal(new DateTime(2026, 3, 5), new DateTime(2026, 5, 10));
            Position.Unanswered!.Count.Should().Be(1);
        }
    }

    private sealed class Source : HttpMessageHandler
    {
        /// <summary>The oldest event the pump holds.</summary>
        public DateTime First { get; set; } = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

        public Func<string, CancellationToken, Task<HttpStatusCode>> Meets { get; set; } = (_, _) => Task.FromResult(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/bff/pumper/", StringComparison.Ordinal))
                return Of(TandemPumpLogJson.Pumper(Assignment, "2026-05-20T10:00:00", $"{First:yyyy-MM-ddTHH:mm:ss}", "2026-05-20T10:00:00"));

            var window = url.Split("startDate=")[1][..10];
            var status = await Meets(window, cancellationToken);
            return status is HttpStatusCode.OK
                ? Of(TandemPumpLogJson.PumpLogs(
                    window switch
                    {
                        "2026-03-01" => [Logs.Cgm(1000, "2026-03-05T08:00:00", "2026-03-05T08:00:00", 120)],
                        "2026-04-26" => [Logs.Cgm(1300, "2026-05-10T08:00:00", "2026-05-10T08:00:00", 140)],
                        _ => [],
                    },
                    []))
                : new HttpResponseMessage(status);
        }

        private static HttpResponseMessage Of(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class Tokens() : TandemAuthTokenProvider(
        new HttpClient(),
        new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
        ResolvedTenant.Accessor(),
        NullLogger<TandemAuthTokenProvider>.Instance,
        Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>
            AcquireTokenAsync(TandemConnectorConfiguration config, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                ("token", DateTime.UtcNow.AddHours(1), new Dictionary<string, string> { [PumperIdKey] = "pumper-1" }));
    }
}
