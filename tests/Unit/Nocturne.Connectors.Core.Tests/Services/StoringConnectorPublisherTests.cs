using FluentAssertions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>The device status keys of the double match the store's: a status is keyed on its id.</summary>
public class StoringConnectorPublisherTests
{
    private static DeviceStatus Status(string? id, string device) => new() { Id = id, Device = device };

    private static Task PublishAsync(StoringConnectorPublisher store, params DeviceStatus[] statuses) =>
        store.PublishDeviceStatusAsync(statuses, "test", WriteOrigin.Live);

    [Fact]
    public async Task ARepeatedStatusId_ReplacesTheStoredStatus()
    {
        var store = new StoringConnectorPublisher();

        await PublishAsync(store, Status("a1", "first"));
        await PublishAsync(store, Status("a1", "second"));

        store.Stored.Should().ContainSingle().Which.Value.Should().BeOfType<DeviceStatus>()
            .Which.Device.Should().Be("second");
        store.Offered[nameof(DeviceStatus)].Should().Be(2);
    }

    [Fact]
    public async Task ARepeatedStatusIdOnTheRecentPath_IsSkipped()
    {
        var store = new StoringConnectorPublisher();

        await PublishAsync(store, Status("a1", "first"));
        await store.PublishRecentDeviceStatusAsync([Status("a1", "second"), Status("a2", "other")], "test", WriteOrigin.Live);

        store.Stored.Select(s => ((DeviceStatus)s.Value).Device).Should().BeEquivalentTo("first", "other");
    }

    [Fact]
    public async Task StatusesWithDifferentIds_AreStoredSeparately()
    {
        var store = new StoringConnectorPublisher();

        await PublishAsync(store, Status("a1", "first"), Status("a2", "second"));

        store.Stored.Keys.Select(k => k.Key).Should().BeEquivalentTo("a1", "a2");
    }

    [Fact]
    public async Task AStatusWithNoId_IsCountedNotDeduplicated_NotStoredAndNotUnkeyed()
    {
        var store = new StoringConnectorPublisher();

        await PublishAsync(store, Status(null, "first"), Status("", "second"));

        store.Stored.Should().BeEmpty();
        store.Unkeyed.Should().BeEmpty();
        store.NotDeduplicated[nameof(DeviceStatus)].Should().Be(2);
    }
}
