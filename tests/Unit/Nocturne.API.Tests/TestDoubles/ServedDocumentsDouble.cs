using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>What reads serve of each legacy collection, by id, and the writes that overlap over it.</summary>
internal sealed class ServedDocumentsDouble
{
    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly ServiceProvider _services;

    public ServedDocumentsDouble()
    {
        var entries = new Mock<IEntryService>();
        entries.Setup(s => s.GetEntryByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Entry>(id));
        entries.Setup(s => s.GetUploadedEntryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => StoredUnserved.Contains(id) ? new Entry { Id = id } : null);
        var statuses = new Mock<IDeviceStatusService>();
        statuses.Setup(s => s.GetDeviceStatusByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<DeviceStatus>(id));
        statuses.Setup(s => s.GetDeviceStatusTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => StoredUnserved.Contains(id) ? [] : [new StoredTombstone("pump_snapshots", Guid.NewGuid(), null, true)]);
        var activities = new Mock<IActivityService>();
        activities.Setup(s => s.GetStoredActivitiesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Activity>(id) is { } activity ? SharedByTwoKinds ? [activity, activity] : [activity] : []);
        var profiles = new Mock<IProfileProjectionService>();
        profiles.Setup(s => s.GetProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Profile>(id));
        var foods = new Mock<IFoodRepository>();
        foods.Setup(s => s.GetFoodByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<Food>(id));

        var heartRates = new Mock<IHeartRateService>();
        heartRates.Setup(s => s.GetHeartRateByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<HeartRate>(id));
        var stepCounts = new Mock<IStepCountService>();
        stepCounts.Setup(s => s.GetStepCountByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<StepCount>(id));
        var bodyWeights = new Mock<IBodyWeightService>();
        bodyWeights.Setup(s => s.GetBodyWeightByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<BodyWeight>(id));
        var fluidIntakes = new Mock<IFluidIntakeService>();
        fluidIntakes.Setup(s => s.GetFluidIntakeByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Read<FluidIntake>(id));

        _services = new ServiceCollection()
            .AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor())
            .AddSingleton(entries.Object).AddSingleton(statuses.Object).AddSingleton(activities.Object)
            .AddSingleton(profiles.Object).AddSingleton(foods.Object)
            .AddSingleton(heartRates.Object).AddSingleton(stepCounts.Object).AddSingleton(bodyWeights.Object).AddSingleton(fluidIntakes.Object)
            .BuildServiceProvider();
    }

    /// <summary>The documents reads serve.</summary>
    public Dictionary<string, object> Served { get; } = [];

    public bool SharedByTwoKinds { get; set; }

    /// <summary>The ids of entries and statuses that are stored and that no legacy read serves.</summary>
    public HashSet<string> StoredUnserved { get; } = [];

    public bool WriterIsClamped { get; set; }

    public int Reads { get; private set; }

    /// <summary>Thrown by every read, when set.</summary>
    public Exception? Fails { get; set; }

    /// <summary>What one request has of it.</summary>
    public ServedDocuments OfARequest() => new(
        new OverlappingWrites(_recent, SettableTenantAccessor.Resolved(), NullLogger<OverlappingWrites>.Instance),
        _services.GetRequiredService<IServiceScopeFactory>(), SettableTenantAccessor.Resolved(),
        Mock.Of<ICategoryReadContext>(reader => reader.IsHistoryClamped == WriterIsClamped), NullLogger<ServedDocuments>.Instance);

    private T? Read<T>(string id) where T : class
    {
        Reads++;
        return Fails is null ? Served.GetValueOrDefault(id) as T : throw Fails;
    }
}
