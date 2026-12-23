using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nocturne.API.Extensions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

public class ConnectorSyncBudgetTests
{
    // A waiter that must stay blocked is watched this long; it is part of the assertion, not a hang guard.
    private static readonly TimeSpan StaysBlockedFor = TimeSpan.FromMilliseconds(200);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_RejectsABudgetNoSyncCouldFit(int slots)
    {
        var construct = () => new ConnectorSyncBudget(slots);

        construct.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task AcquireAsync_HoldsAtTheBudget_UntilALeaseIsReturned()
    {
        var budget = new ConnectorSyncBudget(slots: 1);

        var held = await budget.AcquireAsync(CancellationToken.None);
        var waiting = budget.AcquireAsync(CancellationToken.None).AsTask();

        (await Task.WhenAny(waiting, Task.Delay(StaysBlockedFor)))
            .Should().NotBe(waiting, "the budget is exhausted while the first lease is held");
        budget.InFlight.Should().Be(1);

        held.Dispose();

        (await Task.WhenAny(waiting, Task.Delay(Eventually.DefaultPatience)))
            .Should().Be(waiting, "returning the lease hands the slot to the waiter");
        budget.InFlight.Should().Be(1);

        (await waiting).Dispose();
        budget.InFlight.Should().Be(0);
    }

    [Fact]
    public async Task Lease_DisposedTwice_ReturnsTheSlotOnce()
    {
        var budget = new ConnectorSyncBudget(slots: 1);

        var lease = await budget.AcquireAsync(CancellationToken.None);
        lease.Dispose();
        lease.Dispose();

        budget.InFlight.Should().Be(0, "a second dispose must not over-release the semaphore");
    }

    [Fact]
    public async Task AcquireAsync_CancelledWhileWaiting_LeavesTheHeldSlotAlone()
    {
        var budget = new ConnectorSyncBudget(slots: 1);
        using var cts = new CancellationTokenSource();

        using var held = await budget.AcquireAsync(CancellationToken.None);
        var waiting = budget.AcquireAsync(cts.Token).AsTask();

        cts.Cancel();

        await waiting.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        budget.InFlight.Should().Be(1);
    }

    [Fact]
    public void FromConfiguration_WithNothingSet_RunsOnTheDefault()
    {
        var budget = ConnectorSyncBudget.FromConfiguration(new ConfigurationBuilder().Build(), out var refused);

        budget.Slots.Should().Be(ConnectorSyncBudget.DefaultSlots);
        refused.Should().BeEmpty();
    }

    [Theory]
    [InlineData("hunter2")]
    [InlineData("5.5")]
    [InlineData("0")]
    [InlineData("-3")]
    public void FromConfiguration_WithASettingItCannotUse_RunsOnTheDefaultAndNamesTheKey(string text)
    {
        var budget = ConnectorSyncBudget.FromConfiguration(Slots(text), out var refused);

        budget.Slots.Should().Be(ConnectorSyncBudget.DefaultSlots);
        refused.Should().Equal("Connectors:Settings:SyncSlots");
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("0x10", 16)]
    [InlineData("", ConnectorSyncBudget.DefaultSlots)]
    public void FromConfiguration_WithASettingItCanUse_RefusesNothing(string text, int slots)
    {
        ConnectorSyncBudget.FromConfiguration(Slots(text), out var refused).Slots.Should().Be(slots);
        refused.Should().BeEmpty();
    }

    [Fact]
    public async Task TheHostStartsOnABadSettingAndWarnsWithoutItsValue()
    {
        using var logs = new ListLoggerProvider();
        var services = new ServiceCollection().AddLogging(logging => logging.AddProvider(logs));
        services.AddConnectorInfrastructure(Slots("hunter2"));
        await using var host = services.BuildServiceProvider();

        var warning = services.Single(service => service.ImplementationType?.Name == "RefusedConnectorSettingsWarning");
        await ((IHostedService)ActivatorUtilities.CreateInstance(host, warning.ImplementationType!)).StartAsync(CancellationToken.None);

        host.GetRequiredService<ConnectorSyncBudget>().Slots.Should().Be(ConnectorSyncBudget.DefaultSlots);
        logs.Logger.WarningEvents.Select(entry => entry.Properties["SettingKey"]).Should().Equal("Connectors:Settings:SyncSlots");
        logs.Logger.Text.Should().NotContain(text => text.Contains("hunter2"));
    }

    private static IConfiguration Slots(string text) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("Connectors:Settings:SyncSlots", text)])
            .Build();

    [Theory]
    [InlineData("Connectors:Settings:SyncSlots")]
    [InlineData("Parameters:Connectors:Settings:SyncSlots")]
    public void FromConfiguration_ReadsTheSharedConnectorSettings(string key)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(key, "6")])
            .Build();

        var budget = ConnectorSyncBudget.FromConfiguration(configuration, out _);

        budget.Slots.Should().Be(6);
    }
}
