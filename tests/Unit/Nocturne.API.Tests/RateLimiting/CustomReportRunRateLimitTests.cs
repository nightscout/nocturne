using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Extensions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.RateLimiting;

/// <summary>
/// A custom report run holds the readings it reads until it ends, so a tenant may have only a few in flight at once.
/// </summary>
[Trait("Category", "Unit")]
public class CustomReportRunRateLimitTests
{
    [Fact]
    public void TheRunAction_CarriesTheRunPolicy_AndTheValidateActionDoesNot()
    {
        PolicyOn(nameof(CustomReportsController.RunCustomReport))
            .Should().Be(ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy);
        PolicyOn(nameof(CustomReportsController.ValidateCustomReport))
            .Should().BeNull("validating reads no data, so there is nothing for a limit to bound");
    }

    [Fact]
    public void TheRunPolicy_PartitionsByTheLoweredHost_SoTheLimitIsPerTenant()
    {
        var keys = ServiceRegistrationExtensions.RateLimitPartitionKeys();
        var key = keys[ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy];

        key(ContextFor("Kitchen.Example.com")).Should().Be(key(ContextFor("kitchen.example.com")));
        key(ContextFor("kitchen.example.com")).Should().NotBe(key(ContextFor("garage.example.com")));
    }

    [Fact]
    public async Task AThirdRunOnOneHost_WaitsForAPlace_OldestFirst_AndAnotherHostIsNotHeldUp()
    {
        using var runs = new HeldRuns();
        var client = (runs.Host = await StartAsync(runs)).GetTestClient();

        var first = await runs.SendAsync(client, "tenant-a.example.com", "1");
        var second = await runs.SendAsync(client, "TENANT-A.example.com", "2");
        var third = await runs.SendAsync(client, "tenant-a.example.com", "3");
        var fourth = await runs.SendAsync(client, "tenant-a.example.com", "4");

        runs.Started.Should().Equal(["1", "2"], "the third and fourth wait for a place");
        third.IsCompleted.Should().BeFalse("a run past the limit waits rather than being refused");
        fourth.IsCompleted.Should().BeFalse();

        var other = await runs.SendAsync(client, "tenant-b.example.com", "b");
        runs.Started.Should().Equal("1", "2", "b");

        runs.Finish("1");
        await runs.HasStartedAsync("3");
        runs.Started.Should().Equal("1", "2", "b", "3");

        runs.FinishAll();
        foreach (var finished in await Task.WhenAll(first, second, third, fourth, other).WaitAsync(Eventually.DefaultPatience))
            finished.StatusCode.Should().Be(HttpStatusCode.OK);
        runs.Started.Should().Equal("1", "2", "b", "3", "4");
    }

    [Fact]
    public async Task ARunPastTheLimitAndTheQueue_IsRefusedWithTheRateLimitProblem_AndTheRestAreServed()
    {
        const int admitted = ServiceRegistrationExtensions.CustomReportRunConcurrency + ServiceRegistrationExtensions.CustomReportRunQueue;
        const int refused = 5;
        using var runs = new HeldRuns();
        var client = (runs.Host = await StartAsync(runs)).GetTestClient();

        var sent = new List<Task<HttpResponseMessage>>();
        for (var i = 0; i < admitted + refused; i++)
            sent.Add(await runs.SendAsync(client, "tenant-a.example.com", i.ToString()));

        foreach (var response in await Task.WhenAll(sent.Skip(admitted)).WaitAsync(Eventually.DefaultPatience))
            await response.ShouldBeTheRateLimitProblemAsync();
        sent.Take(admitted).Should().NotContain(run => run.IsCompleted, "the runs within the limit and the queue run or wait");

        runs.FinishAll();
        foreach (var response in await Task.WhenAll(sent.Take(admitted)).WaitAsync(Eventually.DefaultPatience))
            response.StatusCode.Should().Be(HttpStatusCode.OK);

        var later = await runs.SendAsync(client, "tenant-a.example.com", "later");
        (await later.WaitAsync(Eventually.DefaultPatience)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the runs that ended have given their places back");
    }

    /// <summary>The runs a test endpoint has started, each held until the test finishes it.</summary>
    private sealed class HeldRuns : IDisposable
    {
        private readonly ConcurrentDictionary<string, Run> _runs = [];
        private readonly ConcurrentQueue<string> _started = [];
        private readonly TaskCompletionSource _allFinished = Signal();

        /// <summary>The host serving the runs, disposed with them so a test that fails does not wait on the runs it left held.</summary>
        public IHost? Host { get; set; }

        public IReadOnlyList<string> Started => [.. _started];

        /// <summary>Sends a run and returns its answer to come, once the limiter has started, queued or refused the run.</summary>
        public async Task<Task<HttpResponseMessage>> SendAsync(HttpClient client, string host, string id)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/run?id=" + id);
            request.Headers.Host = host;
            var answer = client.SendAsync(request);
            await await Task.WhenAny(Of(id).Decided.Task, answer).WaitAsync(Eventually.DefaultPatience);
            return answer;
        }

        /// <summary>
        /// Stands before the limiter, which takes, queues or refuses a request before its first wait: once
        /// <paramref name="next"/> has returned its task, the limiter has decided.
        /// </summary>
        public Task WatchAsync(HttpContext context, RequestDelegate next)
        {
            var served = next(context);
            Of(context.Request.Query["id"]!).Decided.TrySetResult();
            return served;
        }

        public Task RunAsync(string id)
        {
            _started.Enqueue(id);
            Of(id).Started.TrySetResult();
            return Task.WhenAny(Of(id).Finished.Task, _allFinished.Task);
        }

        public Task HasStartedAsync(string id) => Of(id).Started.Task.WaitAsync(Eventually.DefaultPatience);

        public void Finish(string id) => Of(id).Finished.TrySetResult();

        /// <summary>Finishes every run, those that start later included.</summary>
        public void FinishAll() => _allFinished.TrySetResult();

        public void Dispose()
        {
            FinishAll();
            Host?.Dispose();
        }

        private Run Of(string id) => _runs.GetOrAdd(id, _ => new Run(Signal(), Signal(), Signal()));

        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed record Run(TaskCompletionSource Decided, TaskCompletionSource Started, TaskCompletionSource Finished);
    }

    private static string? PolicyOn(string action) =>
        typeof(CustomReportsController).GetMethod(action)!.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName;

    private static DefaultHttpContext ContextFor(string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        return context;
    }

    /// <summary>The registered limiter over a run endpoint that holds each request until the test finishes it.</summary>
    private static Task<IHost> StartAsync(HeldRuns runs) =>
        new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddMvcCore();
                    services.AddApiRateLimiting();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.Use(runs.WatchAsync);
                    app.UseRateLimiter();
                    app.UseEndpoints(endpoints => endpoints
                        .MapPost("/run", async (string id) =>
                        {
                            await runs.RunAsync(id);
                            return Results.Ok();
                        })
                        .RequireRateLimiting(ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy));
                }))
            .StartAsync();
}
