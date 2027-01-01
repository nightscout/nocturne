using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

/// <summary>The one place a test builds a <see cref="DeviceActionProvider"/>.</summary>
internal static class DeviceActionProviders
{
    /// <summary>A provider with no device connected unless <paramref name="connections"/> says so.</summary>
    public static DeviceActionProvider Build(
        INocturneDbContextFactory contexts,
        ISignalRBroadcastService broadcast,
        ClientDeviceConnections? connections = null,
        TimeProvider? clock = null,
        ILogger<DeviceActionProvider>? logger = null) =>
        new(broadcast, contexts, connections ?? new ClientDeviceConnections(),
            new MemoryCache(new MemoryCacheOptions()), logger ?? NullLogger<DeviceActionProvider>.Instance, clock ?? TimeProvider.System);

    /// <summary>A provider with one Companion of <paramref name="tenant"/> registered and connected.</summary>
    public static DeviceActionProvider WithCompanion(
        IDbContextFactory<NocturneDbContext> contexts, Guid tenant, ISignalRBroadcastService broadcast)
    {
        var connections = new ClientDeviceConnections();
        connections.Add(tenant, Register(
            contexts, tenant, DeviceKinds.Companion, capabilities: [DeviceCapabilities.Notify, DeviceCapabilities.TrayFlash]), "connection-1");
        return Build(contexts.AsNocturneFactory(), broadcast, connections);
    }

    /// <summary>
    /// Registers a device of <paramref name="kind"/> that can do <paramref name="capabilities"/>, by default
    /// only notify, and returns the grant it is paired under.
    /// </summary>
    public static Guid Register(
        IDbContextFactory<NocturneDbContext> contexts, Guid tenant, string kind, Guid? owner = null, string[]? capabilities = null)
    {
        var grant = Guid.NewGuid();
        using var db = contexts.CreateDbContext();
        db.ClientDevices.Add(new ClientDeviceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            SubjectId = owner ?? Guid.NewGuid(),
            GrantId = grant,
            InstallId = Guid.NewGuid().ToString(),
            Kind = kind,
            Capabilities = capabilities ?? [DeviceCapabilities.Notify],
        });
        db.SaveChanges();
        return grant;
    }
}
