using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>How many listeners a connector starts and stops at once, and what one that hangs or fails holds up.</summary>
public class ConnectorListenerConcurrencyTests
{
    private const int Limit = ConnectorBackgroundService<ListenerConfig>.ConcurrentListeners;

    private readonly ConcurrentDictionary<Guid, Listener> _listeners = new();
    private readonly ListLogger<Service> _logger = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListenersStopTogether_UpToTheLimit_AndTheNextWhenOneEnds(bool atShutdown)
    {
        var listeners = Enumerable.Range(0, Limit + 2).Select(_ => Track(new Listener { Hangs = true })).ToList();
        int Stopping() => listeners.Count(l => l.Asked);

        var stopping = StopAsync(atShutdown);
        await Eventually.UntilAsync("the first listeners to be asked to stop", () => Stopping() == Limit);
        await Task.Delay(100);
        Stopping().Should().Be(Limit);

        listeners.First(l => l.Asked).End();
        await Eventually.UntilAsync("the next one to be asked", () => Stopping() == Limit + 1);
        foreach (var listener in listeners)
            listener.End();

        await stopping.WaitAsync(Eventually.DefaultPatience);
        _listeners.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopThatHangsOrFails_HoldsUpNoOther(bool atShutdown)
    {
        var hanging = Track(new Listener { Hangs = true });
        Track(new Listener { Fails = true });
        var others = Enumerable.Range(0, 2 * Limit).Select(_ => Track(new Listener())).ToList();

        var stopping = StopAsync(atShutdown);
        await Eventually.UntilAsync("the others to stop", () => others.All(l => l.Asked) && _listeners.IsEmpty);
        stopping.IsCompleted.Should().BeFalse();
        hanging.End();

        await stopping.WaitAsync(Eventually.DefaultPatience);
        _logger.Messages.Should().ContainSingle(m => m.Contains("Error disposing a"));
    }

    [Fact]
    public async Task AStopThatHangs_DoesNotHoldTheStartsOfAPass_AndTheTwoShareTheLimit()
    {
        var hanging = Enumerable.Range(0, Limit - 1).Select(_ => Track(new Listener { Hangs = true })).ToList();
        var tenants = Enumerable.Range(0, 5).Select(i => new ActiveTenant(Guid.NewGuid(), $"site-{i}", $"Site {i}", IsDemo: false)).ToList();
        var kept = Track(new Listener(), tenants[0].Id);
        var (running, most, started) = (0, 0, 0);

        var pass = new Service(_logger).PassAsync(_listeners, tenants, async (_, _) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await Task.Yield();
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref started);
        });
        await Eventually.UntilAsync("each active site to be started", () => Volatile.Read(ref started) == tenants.Count);

        pass.IsCompleted.Should().BeFalse();
        most.Should().Be(1, "the stops that hang leave one place");
        kept.Asked.Should().BeFalse("its tenant is active");
        foreach (var listener in hanging)
            listener.End();
        await pass.WaitAsync(Eventually.DefaultPatience);
        _listeners.Keys.Should().Equal(tenants[0].Id);
    }

    private Listener Track(Listener listener, Guid? tenantId = null) => _listeners[tenantId ?? Guid.NewGuid()] = listener;

    private Task StopAsync(bool atShutdown)
    {
        var service = new Service(_logger);
        return atShutdown ? service.StopAllAsync(_listeners) : service.PassAsync(_listeners, [], (_, _) => Task.CompletedTask);
    }

    private sealed class Listener
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _asked;

        public bool Hangs { get; init; }

        public bool Fails { get; init; }

        public bool Asked => _asked;

        public void End() => _ended.TrySetResult();

        public Task StopAsync()
        {
            _asked = true;
            return Fails ? Task.FromException(new InvalidOperationException("already ended"))
                : Hangs ? _ended.Task
                : Task.CompletedTask;
        }
    }

    [ConnectorRegistration("ListenerConnector", "listener-connector", "LISTENERCONNECTOR", "ListenerConnector", Manufacturer = null, Relay = false)]
    private sealed class ListenerConfig : BaseConnectorConfiguration;

    private sealed class Service(ILogger logger)
        : ConnectorBackgroundService<ListenerConfig>(new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), logger, new FakeTimeProvider())
    {
        public Task StopAllAsync(ConcurrentDictionary<Guid, Listener> listeners) => StopListenersAsync(listeners, l => l.StopAsync());

        public Task PassAsync(
            ConcurrentDictionary<Guid, Listener> listeners, IReadOnlyList<ActiveTenant> active, Func<ActiveTenant, CancellationToken, Task> start) =>
            SuperviseListenersAsync(listeners, active, start, l => l.StopAsync(), CancellationToken.None);

        protected override Task<SyncResult> PerformSyncAsync(
            IServiceProvider scopeProvider, ListenerConfig config, CancellationToken cancellationToken, ISyncProgressReporter? progressReporter = null) =>
            Task.FromResult(new SyncResult { Success = true });
    }
}
