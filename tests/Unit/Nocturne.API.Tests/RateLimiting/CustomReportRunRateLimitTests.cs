using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Extensions;

namespace Nocturne.API.Tests.RateLimiting;

/// <summary>
/// A custom report run holds the readings it reads until it ends, so a tenant may have only a few in flight at once.
/// </summary>
[Trait("Category", "Unit")]
public class CustomReportRunRateLimitTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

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
        var keys = ServiceRegistrationExtensions.RateLimitPartitionKeys(
            new Nocturne.API.RateLimiting.ClientRateLimitKey(new ConfigurationBuilder().Build()));
        var key = keys[ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy];

        key(ContextFor("Kitchen.Example.com")).Should().Be(key(ContextFor("kitchen.example.com")));
        key(ContextFor("kitchen.example.com")).Should().NotBe(key(ContextFor("garage.example.com")));
    }

    [Fact]
    public async Task AThirdRunOnOneHost_WaitsForAPlace_OldestFirst_AndAnotherHostIsNotHeldUp()
    {
        using var runs = new HeldRuns();
        var client = (runs.Host = await StartAsync(runs)).GetTestClient();

        var first = client.SendAsync(Run("tenant-a.example.com", "1"));
        var second = client.SendAsync(Run("TENANT-A.example.com", "2"));
        await runs.StartedAsync(2);
        var third = client.SendAsync(Run("tenant-a.example.com", "3"));
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        var fourth = client.SendAsync(Run("tenant-a.example.com", "4"));
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        runs.Started.Should().BeEquivalentTo(["1", "2"], "the third and fourth wait for a place");
        third.IsCompleted.Should().BeFalse("a run past the limit waits rather than being refused");

        var other = client.SendAsync(Run("tenant-b.example.com", "b"));
        await runs.StartedAsync(3);
        runs.Started.Should().EndWith("b");

        runs.Finish(1);
        await runs.StartedAsync(4);
        runs.Started.Skip(2).Should().Equal("b", "3");

        runs.Finish(10);
        foreach (var finished in await Task.WhenAll(first, second, third, fourth, other))
            finished.StatusCode.Should().Be(HttpStatusCode.OK);
        runs.Started.Skip(2).Should().Equal("b", "3", "4");
    }

    [Fact]
    public async Task ARunPastTheLimitAndTheQueue_IsRefusedWithTheRateLimitProblem_AndTheRestAreServed()
    {
        const int admitted = ServiceRegistrationExtensions.CustomReportRunConcurrency + ServiceRegistrationExtensions.CustomReportRunQueue;
        const int refused = 5;
        using var runs = new HeldRuns();
        var client = (runs.Host = await StartAsync(runs)).GetTestClient();

        var sent = Enumerable.Range(0, admitted + refused)
            .Select(i => client.SendAsync(Run("tenant-a.example.com", i.ToString())))
            .ToList();
        await runs.StartedAsync(ServiceRegistrationExtensions.CustomReportRunConcurrency);
        await Until(() => sent.Count(t => t.IsCompleted) == refused);
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        var turnedAway = sent.Where(t => t.IsCompleted).ToList();
        turnedAway.Should().HaveCount(refused, "the runs past the limit and the queue are answered at once and the others wait or run");
        foreach (var response in turnedAway)
            await response.Result.ShouldBeTheRateLimitProblemAsync();

        runs.Finish(admitted);
        var answers = await Task.WhenAll(sent);
        answers.Count(a => a.StatusCode == HttpStatusCode.OK).Should().Be(admitted);
        answers.Count(a => a.StatusCode == HttpStatusCode.TooManyRequests).Should().Be(refused);

        runs.Finish(1);
        (await client.SendAsync(Run("tenant-a.example.com", "later"))).StatusCode
            .Should().Be(HttpStatusCode.OK, "the runs that ended have given their places back");
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should hold within the time allowed");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    /// <summary>The runs a test endpoint has started, each held until the test finishes one.</summary>
    private sealed class HeldRuns : IDisposable
    {
        private readonly SemaphoreSlim _leave = new(0);
        private readonly List<string> _started = [];

        /// <summary>The host serving the runs, disposed with them so a test that fails does not wait on the runs it left held.</summary>
        public IHost? Host { get; set; }

        public IReadOnlyList<string> Started
        {
            get
            {
                lock (_started)
                    return [.. _started];
            }
        }

        public async Task RunAsync(string id)
        {
            lock (_started)
                _started.Add(id);
            await _leave.WaitAsync();
        }

        public void Finish(int count) => _leave.Release(count);

        public Task StartedAsync(int count) => Until(() => Started.Count >= count);

        public void Dispose()
        {
            _leave.Release(int.MaxValue / 2);
            Host?.Dispose();
            _leave.Dispose();
        }
    }

    private static string? PolicyOn(string action) =>
        typeof(CustomReportsController).GetMethod(action)!.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName;

    private static DefaultHttpContext ContextFor(string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        return context;
    }

    private static HttpRequestMessage Run(string host, string id)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/run?id=" + id);
        request.Headers.Host = host;
        return request;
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
                    services.AddApiRateLimiting(new ConfigurationBuilder().Build());
                })
                .Configure(app =>
                {
                    app.UseRouting();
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
