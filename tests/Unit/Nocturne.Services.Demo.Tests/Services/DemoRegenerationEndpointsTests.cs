using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Services.Demo.Configuration;
using Nocturne.Services.Demo.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Services.Demo.Tests.Services;

/// <summary>
/// <c>/regenerate</c> and <c>/reconfigure</c> accept a request only when the service's loop will run it, and otherwise
/// say why nothing will.
/// </summary>
public class DemoRegenerationEndpointsTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private const string Provision = "POST /api/v4/admin/demo/provision";
    private const string Reset = "POST /api/v4/admin/demo/reset";

    public static TheoryData<string> Endpoints => [nameof(DemoRegenerationEndpoints.Regenerate), nameof(DemoRegenerationEndpoints.Reconfigure)];

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task With_demo_mode_disabled_a_request_is_refused_as_unavailable(string endpoint)
    {
        var api = new Api();
        await using var run = await StartAsync(api, enabled: false);
        await Eventually.UntilAsync("the service to stop", () => run.Service.ExecuteTask!.IsCompleted);

        var result = run.Call(endpoint);

        Detail(result).Should().Contain("Demo mode is disabled");
        run.Service.State.Should().Be(DemoServiceState.Stopped);
        api.Calls.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task While_the_tenant_is_provisioned_a_request_is_refused_as_unavailable(string endpoint)
    {
        var api = new Api { ProvisionHangs = true };
        await using var run = await StartAsync(api);
        await Eventually.UntilAsync("the provisioning call", () => api.Calls.Contains(Provision));

        var result = run.Call(endpoint);

        Detail(result).Should().Contain("still being provisioned");
        run.Service.State.Should().Be(DemoServiceState.Provisioning, "a refused reconfigure pauses nothing");
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task After_provisioning_failed_a_request_is_refused_as_unavailable(string endpoint)
    {
        var api = new Api { ProvisionFails = true };
        await using var run = await StartAsync(api);
        await run.AdvanceUntilAsync("the service to give up provisioning", () => run.Service.ExecuteTask!.IsCompleted);

        var result = run.Call(endpoint);

        Detail(result).Should().Contain("could not be provisioned");
        api.Calls.Should().NotContain(Reset);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Once_the_service_has_stopped_a_request_is_refused_as_unavailable(string endpoint)
    {
        var api = new Api();
        await using var run = await StartAsync(api);
        await run.AdvanceUntilAsync("the loop to run", () => run.Service.WhyNoLoop is null);
        await run.Service.StopAsync(CancellationToken.None);

        var result = run.Call(endpoint);

        Detail(result).Should().Contain("not running");
        api.Calls.Should().NotContain(Reset);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task After_the_service_is_stopped_a_request_is_refused_though_the_loop_still_runs(string endpoint)
    {
        var api = new Api();
        await using var run = await StartAsync(api);
        await run.AdvanceUntilAsync("the loop to run", () => run.Service.WhyNoLoop is null);
        await run.StopAndAwaitParkedAsync();

        var result = run.Call(endpoint);

        Detail(result).Should().Contain("is stopped");
        run.Service.State.Should().Be(DemoServiceState.Stopped, "a refused reconfigure pauses nothing");
        run.Advance(TimeSpan.FromHours(1));
        await Task.Delay(SettleTime);
        api.Calls.Should().NotContain(Reset);
    }

    [Fact]
    public async Task After_the_service_is_stopped_the_loop_sleeps_until_it_is_woken()
    {
        var clock = new CountingClock(new DateTimeOffset(Now));
        await using var run = await StartAsync(new Api(), clock: clock);
        await run.AdvanceUntilAsync("the loop to run", () => run.Service.WhyNoLoop is null);
        await run.StopAndAwaitParkedAsync();

        var readsOnceSettled = clock.Reads;
        run.Advance(TimeSpan.FromHours(1));
        await Task.Delay(SettleTime);

        clock.Reads.Should().Be(readsOnceSettled, "a stopped loop that is past its next generation waits for a wake instead of looping");
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task With_the_loop_running_a_request_is_accepted_and_the_loop_resets_the_demo(string endpoint)
    {
        var api = new Api();
        await using var run = await StartAsync(api);
        await run.AdvanceUntilAsync("the loop to run", () => run.Service.WhyNoLoop is null);
        api.Calls.Should().NotContain(Reset, "a start over fresh data keeps it");

        var result = run.Call(endpoint);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        await run.AdvanceUntilAsync("the requested reset", () => api.Calls.Contains(Reset));
    }

    private static string? Detail(IResult result)
    {
        var problem = result.Should().BeOfType<ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        return problem.ProblemDetails.Detail;
    }

    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(200);

    private static async Task<Run> StartAsync(Api api, bool enabled = true, FakeTimeProvider? clock = null)
    {
        clock ??= new FakeTimeProvider(new DateTimeOffset(Now));
        var options = Options.Create(new DemoModeConfiguration { Enabled = enabled, BackfillDays = 90, VisitorResetIntervalMinutes = 0 });
        var service = new DemoDataHostedService(
            new DemoApiClient(new FakeHttpClientFactory(api), clock, NullLogger<DemoApiClient>.Instance),
            options,
            new DemoDataGenerator(
                options,
                new DemoClock(clock, TimeZoneInfo.Utc),
                NullLogger<DemoDataGenerator>.Instance,
                NullLoggerFactory.Instance),
            new DemoServiceHealthCheck(NullLogger<DemoServiceHealthCheck>.Instance),
            clock,
            NullLogger<DemoDataHostedService>.Instance);
        await service.StartAsync(CancellationToken.None);
        return new Run(service, clock);
    }

    private sealed class Run(DemoDataHostedService service, FakeTimeProvider clock) : IAsyncDisposable
    {
        public DemoDataHostedService Service => service;

        public void Advance(TimeSpan by) => clock.Advance(by);

        public IResult Call(string endpoint) => endpoint == nameof(DemoRegenerationEndpoints.Regenerate)
            ? DemoRegenerationEndpoints.Regenerate(service, clock)
            : DemoRegenerationEndpoints.Reconfigure(service, clock);

        public Task AdvanceUntilAsync(string description, Func<bool> condition) =>
            Eventually.UntilAsync(
                description,
                condition,
                step: TimeSpan.FromMilliseconds(5),
                eachStep: () => clock.Advance(TimeSpan.FromSeconds(30)));

        /// <summary>
        /// Stops the service and advances the clock until its loop is waiting in the stopped state. Every clock read of
        /// the iteration that saw the stop has happened by then.
        /// </summary>
        public async Task StopAndAwaitParkedAsync()
        {
            var parked = new ManualResetEventSlim();
            service.BeforeWait = () =>
            {
                if (service.State == DemoServiceState.Stopped)
                    parked.Set();
            };
            service.Stop();
            await AdvanceUntilAsync("the stopped loop to wait", () => parked.IsSet);
            service.BeforeWait = null;
        }

        public async ValueTask DisposeAsync() => await service.StopAsync(CancellationToken.None);
    }

    private sealed class CountingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref _reads);
            return base.GetUtcNow();
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("http://demo.test/") };
    }

    /// <summary>The demo admin and tenant endpoints over a tenant holding fresh data, so a start keeps it.</summary>
    private sealed class Api : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly List<string> _calls = [];

        public bool ProvisionHangs { get; init; }

        public bool ProvisionFails { get; init; }

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_calls)
                    return [.. _calls];
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            lock (_calls)
                _calls.Add(call);

            if (call == Provision && ProvisionHangs)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (call == Provision && ProvisionFails)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            return call switch
            {
                Provision or "GET /api/v4/admin/demo/status" =>
                    Ok(new { tenantId = "demo", isActive = true, lastResetAt = Now.AddDays(-1) }),
                "GET /api/v4/glucose/sensor" => Ok(new
                {
                    data = new[]
                    {
                        new
                        {
                            mgdl = 120.0,
                            timestamp = request.RequestUri.Query.Contains("timestamp_asc") ? Now.AddDays(-91) : Now.AddMinutes(-2),
                        },
                    },
                }),
                "POST /api/v4/admin/demo/seed-extras" or "GET /api/v4/admin/demo/seed-status" =>
                    Ok(new { pending = false, lastCompletedAt = Now }),
                _ => Ok(new { }),
            };
        }

        private static HttpResponseMessage Ok(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: Json) };
    }
}
