using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.BackgroundServices;

public class ConnectorRealtimeSupervisorTests
{
    /// <summary>
    /// Listeners start when the host does, and every supervision interval after that the pass runs
    /// again, which is what replaces a listener that has died.
    /// </summary>
    [Fact]
    public async Task ListenersStartAtOnce_AndAgainEverySupervisionInterval()
    {
        var clock = new FakeTimeProvider();
        var poller = new FakeListenerPoller();
        var sut = Supervisor(clock, poller);

        await sut.StartAsync(default);
        try
        {
            await poller.WaitForStartsAsync(1);

            clock.Advance(ConnectorRealtimeSupervisor.SupervisionInterval - TimeSpan.FromSeconds(1));
            await Task.Delay(100);
            poller.Starts.Should().Be(1, "the pass is not repeated inside the interval");

            clock.Advance(TimeSpan.FromSeconds(1));
            await poller.WaitForStartsAsync(2);
        }
        finally
        {
            await sut.StopAsync(default);
        }

        poller.Stops.Should().Be(1, "shutdown tears the listeners down");
    }

    [Fact]
    public async Task APollerWhoseListenersFailToStart_DoesNotKeepTheOthersFromStarting()
    {
        var failing = new FakeListenerPoller { Throws = true };
        var healthy = new FakeListenerPoller();

        await Supervisor(new FakeTimeProvider(), failing, healthy).SuperviseAsync(default);

        failing.Starts.Should().Be(1);
        healthy.Starts.Should().Be(1);
    }

    [Fact]
    public async Task APollerWhosePassHangs_DoesNotKeepTheOthersFromStarting()
    {
        var release = new TaskCompletionSource();
        var hanging = new FakeListenerPoller { Starting = release.Task };
        var healthy = new FakeListenerPoller();

        var pass = Supervisor(new FakeTimeProvider(), hanging, healthy).SuperviseAsync(default);

        await healthy.WaitForStartsAsync(1);
        pass.IsCompleted.Should().BeFalse();
        release.SetResult();
        await pass.WaitAsync(Eventually.DefaultPatience);
    }

    [Fact]
    public async Task AtShutdown_APollerWhoseListenersDoNotStop_DoesNotKeepTheOthersFromStopping()
    {
        var release = new TaskCompletionSource();
        var hanging = new FakeListenerPoller { Stopping = release.Task };
        var failing = new FakeListenerPoller { Stopping = Task.FromException(new InvalidOperationException("upstream unreachable")) };
        var healthy = new FakeListenerPoller();
        var sut = Supervisor(new FakeTimeProvider(), hanging, failing, healthy);
        await sut.StartAsync(default);
        await healthy.WaitForStartsAsync(1);

        var stopping = sut.StopAsync(default);
        await Eventually.UntilAsync("the other pollers to stop", () => failing.Stops == 1 && healthy.Stops == 1);
        stopping.IsCompleted.Should().BeFalse("the supervisor waits for the one that hangs");
        release.SetResult();

        await stopping.WaitAsync(Eventually.DefaultPatience);
        await sut.ExecuteTask!;
    }

    [Fact]
    public async Task WithNoListenerPollers_TheSupervisorEndsAtOnce()
    {
        var sut = new ConnectorRealtimeSupervisor([new PlainJob()], new FakeTimeProvider(), NullLogger<ConnectorRealtimeSupervisor>.Instance);

        await sut.StartAsync(default);

        await sut.ExecuteTask!.WaitAsync(Eventually.DefaultPatience);
        await sut.StopAsync(default);
    }

    private static ConnectorRealtimeSupervisor Supervisor(TimeProvider clock, params FakeListenerPoller[] pollers) =>
        new([new PlainJob(), .. pollers], clock, NullLogger<ConnectorRealtimeSupervisor>.Instance);

    private sealed class PlainJob : IScheduledJob
    {
        public string Name => "plain";

        public JobEnrolment Enrolment => JobEnrolment.PerTenant;

        public Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) => Task.FromResult(JobOutcome.Done);
    }

    private sealed class FakeListenerPoller : IScheduledJob, IConnectorRealtimeListeners
    {
        private int _starts;
        private int _stops;

        public bool Throws { get; init; }

        /// <summary>What a start waits for.</summary>
        public Task Starting { get; init; } = Task.CompletedTask;

        /// <summary>What a stop waits for.</summary>
        public Task Stopping { get; init; } = Task.CompletedTask;

        public int Starts => Volatile.Read(ref _starts);

        public int Stops => Volatile.Read(ref _stops);

        public string Name => $"listener-{GetHashCode()}";

        public JobEnrolment Enrolment => JobEnrolment.PerTenant;

        public Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) => Task.FromResult(JobOutcome.Done);

        public Task StartRealtimeListenersAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _starts);
            return Throws ? Task.FromException(new InvalidOperationException("upstream unreachable")) : Starting;
        }

        public Task StopRealtimeListenersAsync()
        {
            Interlocked.Increment(ref _stops);
            return Stopping;
        }

        public Task WaitForStartsAsync(int count) =>
            Eventually.UntilAsync($"{count} listener starts", () => Starts >= count);
    }
}
