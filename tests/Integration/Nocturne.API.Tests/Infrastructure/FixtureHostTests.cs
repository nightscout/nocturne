using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Seeding;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Infrastructure;

[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class FixtureHostTests : ApiIntegrationTestBase
{
    public FixtureHostTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    /// <summary>A fixture whose first port another process already listens on.</summary>
    private sealed class TakenPortFixture : ApiIntegrationTestFixture, IDisposable
    {
        private readonly TcpListener _holder = new(IPAddress.Loopback, 0);
        private bool _given;

        public TakenPortFixture() => _holder.Start();

        public int TakenPort => ((IPEndPoint)_holder.LocalEndpoint).Port;

        private protected override int NextPort()
        {
            if (_given)
                return FreeLoopbackPort();
            _given = true;
            return TakenPort;
        }

        public void Dispose() => _holder.Dispose();
    }

    [Fact]
    public async Task A_host_whose_port_is_taken_starts_on_another_one()
    {
        using var fixture = new TakenPortFixture();
        try
        {
            await fixture.InitializeAsync();

            new Uri(fixture.ApiBaseUrl).Port.Should().NotBe(fixture.TakenPort);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>Two sockets can both bind a port until one of them listens, and the other's listen then fails.</summary>
    [Fact]
    public void A_port_taken_between_the_bind_and_the_listen_counts_as_taken()
    {
        using var first = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var second = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        first.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        second.Bind(first.LocalEndPoint!);
        first.Listen();
        var refused = second.Invoking(s => s.Listen()).Should().Throw<SocketException>().Which;

        ApiIntegrationTestFixture.IsPortTaken(new IOException("bind", new AggregateException(refused, refused))).Should().BeTrue();
        ApiIntegrationTestFixture.IsPortTaken(new IOException("bind", refused)).Should().BeTrue();
        ApiIntegrationTestFixture.IsPortTaken(
            new IOException("bind", new AggregateException(new SocketException((int)SocketError.AccessDenied)))).Should().BeFalse();
    }

    /// <summary>See <see cref="ApiIntegrationTestFixture.RemoveJobScheduler"/>.</summary>
    [Fact]
    public void The_host_runs_no_job_scheduler_to_write_while_a_cleanup_truncates()
    {
        Fixture.Services.GetServices<IHostedService>().Should().NotContain(s => s is JobScheduler);
    }

    /// <summary>See <see cref="ApiIntegrationTestFixture.RemoveSampleDataLiveFeed"/>.</summary>
    [Fact]
    public void The_host_runs_no_sample_data_live_feed_to_write_while_a_cleanup_truncates()
    {
        Fixture.Services.GetServices<IHostedService>().Should().NotContain(s => s is SampleDataLiveFeedService);
    }

    /// <summary>See <see cref="ApiIntegrationTestFixture.RemoveConnectorRealtime"/>.</summary>
    [Fact]
    public void The_host_opens_no_realtime_connection_to_a_connectors_source()
    {
        Fixture.Services.GetServices<IHostedService>().Should().NotContain(s => s is ConnectorRealtimeSupervisor);
    }

    /// <summary>See <see cref="CleanupEvaluationGate"/>.</summary>
    [Fact]
    public void The_hosts_alert_evaluations_go_through_the_cleanup_gate()
    {
        using var scope = Fixture.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<ICanonicalAlertEvaluator>()
            .Should().BeOfType<CleanupEvaluationGate.GatedEvaluator>();
    }

    /// <summary>
    /// The locks of an evaluation's transition (<see cref="Nocturne.API.Services.Alerts.ExcursionTransitionWriter"/>):
    /// the rule, then its tracker state, which the cleanup's TRUNCATE takes in the other order.
    /// </summary>
    [Fact]
    public async Task A_cleanup_waits_for_an_alert_evaluation_that_holds_a_rule_before_it_reads_the_tracker_state()
    {
        var connectionString = (await Fixture.GetConnectionStringAsync(ServiceNames.PostgreSql))!;
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var evaluation = Fixture.AlertEvaluations.RunAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();
            await using var transaction = await conn.BeginTransactionAsync();
            await conn.ScalarAsync<long>("SELECT count(*) FROM alert_rules");
            holding.SetResult();
            await release.Task;
            await conn.ScalarAsync<long>("SELECT count(*) FROM alert_tracker_state");
            await transaction.CommitAsync();
            return true;
        });
        Task cleanup;
        try
        {
            await Task.WhenAny(holding.Task, evaluation);
            if (evaluation.IsCompleted)
                await evaluation;

            cleanup = Fixture.CleanupDatabaseAsync();
            await Eventually.UntilAsync("the cleanup to hold back alert evaluations", () => Fixture.AlertEvaluations.Closed);
        }
        finally
        {
            release.TrySetResult();
        }

        (await evaluation).Should().BeTrue();
        await cleanup;
        Fixture.AlertEvaluations.Closed.Should().BeFalse();
    }
}
