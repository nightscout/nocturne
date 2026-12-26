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
    private const string ConnectorSource = "tconnectsync-connector";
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
            new RunClockDelays(_clock),
            new Tokens(),
            _clock,
            _store);
        return await service.SyncDataAsync(
            new TandemConnectorConfiguration { Email = "email@example.com", Password = "password", Region = "US", TimeZoneId = "UTC" },
            cancellationToken);
    }

    private IEnumerable<DateTime> Readings => _store.Stored.Values.OfType<SensorGlucose>().Select(reading => reading.Timestamp.Date).Order();

    private TandemPosition Position => _store.State.VendorAsync(ConnectorSource, TandemPosition.StateKey(Assignment)).Result.Deserialize<TandemPosition>()!;

    [Fact]
    public async Task A_window_that_is_answered_503_does_not_open_the_circuit_for_the_ones_after_it()
    {
        _source.Meets = (window, _) => Task.FromResult(window == "2026-03-29" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);

        var result = await RunAsync();

        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
        Readings.Should().Equal(new DateTime(2026, 3, 5), new DateTime(2026, 5, 10), new DateTime(2026, 5, 20));
        result.UnansweredDays.Should().Equal(new UnansweredDays(new DateOnly(2026, 3, 29), new DateOnly(2026, 4, 25)));
        Position.Unanswered!.Count.Should().Be(1);
    }

    private async Task<HttpStatusCode> HangAsync(CancellationToken cancellationToken)
    {
        var never = Task.Delay(Timeout.Infinite, cancellationToken);
        for (var second = 0; second < 600 && !never.IsCompleted; second++)
            _clock.Advance(TimeSpan.FromSeconds(1));
        await never;
        return HttpStatusCode.OK;
    }

    [Theory]
    [InlineData(false, "2026-05-15")]
    [InlineData(true, "2026-05-15")]
    [InlineData(false, "2026-03-01", "2026-03-29")]
    [InlineData(true, "2026-03-01", "2026-03-29")]
    public async Task Bad_windows_nothing_of_the_run_was_answered_beside_are_given_up_and_the_newest_data_is_stored(bool hang, params string[] bad)
    {
        _store.Watermark = DateTime.SpecifyKind(DateTime.Parse(bad[0]), DateTimeKind.Utc).AddHours(12);
        _source.Meets = (window, cancellationToken) => !bad.Contains(window) ? Task.FromResult(HttpStatusCode.OK)
            : hang ? HangAsync(cancellationToken) : Task.FromResult(HttpStatusCode.ServiceUnavailable);

        var givenUp = false;
        for (var run = 0; run < 12; run++)
        {
            _source.Asked.Clear();
            using var stopped = new CancellationTokenSource(ConnectorRunLimits.PerTenantSyncTimeout, _clock);
            var result = await RunAsync(stopped.Token);
            if (run == 0)
            {
                result.Success.Should().BeFalse();
                if (!hang && bad.Length == 2)
                    Readings.Should().Contain(new DateTime(2026, 5, 20), "a source that is not out is asked for every window");
            }

            if (givenUp)
                _source.Asked.Should().NotContain(window => bad.Contains(window), "the stored points stay before the window");
            givenUp = result.Success;
            _clock.Advance(TimeSpan.FromHours(7));
        }

        givenUp.Should().BeTrue();

        Readings.Should().Contain(new DateTime(2026, 5, 20));
        Position.Unanswered.Should().BeNull();
    }

    /// <summary>
    /// Days a person's range left out, which every run reads one piece of beside its own window. Null hangs.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(null, true)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    public async Task Owed_days_that_are_not_answered_are_named_by_each_run_and_given_up_unless_the_rate_was_limited(
        HttpStatusCode? answer, bool givenUp)
    {
        _store.Watermark = new DateTime(2026, 5, 19, 12, 0, 0, DateTimeKind.Utc);
        var owed = new TandemOwedHistory(
            new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 4, 20, 0, 0, 0, DateTimeKind.Utc));
        await _store.State.SetVendorAsync(ConnectorSource, TandemOwedHistory.StateKey(Assignment), JsonSerializer.SerializeToNode(owed));
        _source.Meets = (window, cancellationToken) => window.StartsWith("2026-05", StringComparison.Ordinal)
            ? Task.FromResult(HttpStatusCode.OK)
            : answer is { } status ? Task.FromResult(status) : HangAsync(cancellationToken);

        for (var run = 1; run <= TandemFailedSyncs.Limit; run++)
        {
            (await OwedAsync())!.To.Should().Be(owed.To);
            using var stopped = new CancellationTokenSource(ConnectorRunLimits.PerTenantSyncTimeout, _clock);

            var result = await RunAsync(stopped.Token);

            result.Success.Should().BeTrue();
            result.UnansweredDays.Should().Equal(new UnansweredDays(new DateOnly(2026, 3, 26), new DateOnly(2026, 4, 20)));
            result.Message.Should().Contain("The pump log was not answered for 2026-03-26 to 2026-04-20.");
            _clock.Advance(TimeSpan.FromHours(7));
        }

        (await OwedAsync())!.To.Should().Be(givenUp ? owed.To.AddDays(-25) : owed.To);
    }

    private async Task<TandemOwedHistory?> OwedAsync() =>
        (await _store.State.VendorAsync(ConnectorSource, TandemOwedHistory.StateKey(Assignment))).Deserialize<TandemOwedHistory>();

    [Fact]
    public async Task A_run_whose_every_request_hangs_ends_by_itself_and_counts_no_window()
    {
        using var stopped = new CancellationTokenSource(ConnectorRunLimits.PerTenantSyncTimeout, _clock);
        _source.Meets = (_, cancellationToken) => HangAsync(cancellationToken);

        (await RunAsync(stopped.Token)).Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);

        Position.Unanswered.Should().BeNull();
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
        _source.Meets = (window, cancellationToken) =>
            hanging.Contains(window) ? HangAsync(cancellationToken) : Task.FromResult(HttpStatusCode.OK);

        var result = await RunAsync(stopped.Token);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnreachable);
        (_clock.GetUtcNow() - Now).Should().BeLessThan(ConnectorRunLimits.PerTenantSyncTimeout);
        if (hanging.Length == 1)
        {
            Readings.Should().Equal(new DateTime(2026, 3, 5), new DateTime(2026, 5, 10), new DateTime(2026, 5, 20));
            Position.Unanswered!.Count.Should().Be(1);
        }
    }

    /// <summary>
    /// The delays of <see cref="ProductionRetryDelayStrategy"/>, passed on the run's clock.
    /// </summary>
    private sealed class RunClockDelays(FakeTimeProvider clock) : IRetryDelayStrategy
    {
        public Task ApplyRetryDelayAsync(int attemptNumber, CancellationToken cancellationToken)
        {
            clock.Advance(TimeSpan.FromSeconds(30 * Math.Pow(2, attemptNumber)));
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class Source : HttpMessageHandler
    {
        /// <summary>The first day of each window asked for.</summary>
        public List<string> Asked { get; } = [];

        /// <summary>The oldest event the pump holds.</summary>
        public DateTime First { get; set; } = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

        public Func<string, CancellationToken, Task<HttpStatusCode>> Meets { get; set; } = (_, _) => Task.FromResult(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/bff/pumper/", StringComparison.Ordinal))
                return Of(TandemPumpLogJson.Pumper(Assignment, "2026-05-20T10:00:00", $"{First:yyyy-MM-ddTHH:mm:ss}", "2026-05-20T10:00:00"));

            var window = url.Split("startDate=")[1][..10];
            Asked.Add(window);
            var status = await Meets(window, cancellationToken);
            return status is HttpStatusCode.OK
                ? Of(TandemPumpLogJson.PumpLogs(
                    window switch
                    {
                        "2026-03-01" => [Logs.Cgm(1000, "2026-03-05T08:00:00", "2026-03-05T08:00:00", 120)],
                        "2026-05-20" => [Logs.Cgm(1400, "2026-05-20T08:00:00", "2026-05-20T08:00:00", 150)],
                        "2026-04-26" =>
                        [
                            Logs.Cgm(1300, "2026-05-10T08:00:00", "2026-05-10T08:00:00", 140),
                            Logs.Cgm(1400, "2026-05-20T08:00:00", "2026-05-20T08:00:00", 150),
                        ],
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
