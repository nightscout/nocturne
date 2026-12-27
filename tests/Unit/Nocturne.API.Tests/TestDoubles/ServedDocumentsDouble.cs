using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>What reads serve of each legacy collection, by id, and the writes that overlap over it.</summary>
internal sealed class ServedDocumentsDouble
{
    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly ServiceProvider _services;

    public ServedDocumentsDouble()
    {
        var entries = new Mock<IEntryStore>();
        entries.Setup(s => s.GetStoredByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Entry>(id) is null && !StoredUnserved.Contains(id) ? null : new SensorGlucose());
        entries.Setup(s => s.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Entry>(id, count: false));
        var statuses = new Mock<IDeviceStatusStore>();
        statuses.Setup(s => s.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<DeviceStatus>(id));
        var activities = new Mock<IActivityService>();
        activities.Setup(s => s.GetStoredActivitiesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Activity>(id) is { } activity ? [activity] : []);
        var profiles = new Mock<IProfileProjectionService>();
        profiles.Setup(s => s.GetProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Profile>(id));
        var foods = new Mock<IFoodRepository>();
        foods.Setup(s => s.GetFoodByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Food>(id));
        var settings = new Mock<ISettingsRepository>();
        settings.Setup(s => s.GetSettingsByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Settings>(id));

        _services = new ServiceCollection()
            .AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor())
            .AddScoped<ICategoryReadContext, CategoryReadContext>()
            .AddSingleton(entries.Object).AddSingleton(statuses.Object).AddSingleton(activities.Object)
            .AddSingleton(profiles.Object).AddSingleton(foods.Object).AddSingleton(settings.Object)
            .BuildServiceProvider();
    }

    /// <summary>The documents reads serve.</summary>
    public Dictionary<string, object> Served { get; } = [];

    /// <summary>The ids of entries that are stored and that no legacy read serves.</summary>
    public HashSet<string> StoredUnserved { get; } = [];

    public int Reads { get; private set; }

    /// <summary>Thrown by every read, when set.</summary>
    public Exception? Fails { get; set; }

    /// <summary>What one request has of it.</summary>
    public ServedDocuments OfARequest() => new(
        new OverlappingWrites(_recent, SettableTenantAccessor.Resolved(), NullLogger<OverlappingWrites>.Instance),
        _services.GetRequiredService<IServiceScopeFactory>(), SettableTenantAccessor.Resolved(), NullLogger<ServedDocuments>.Instance);

    private T? Read<T>(string id, bool count = true) where T : class
    {
        if (count)
            Reads++;
        return Fails is null ? Served.GetValueOrDefault(id) as T : throw Fails;
    }
}
