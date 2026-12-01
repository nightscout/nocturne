using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.TestDoubles;

internal static class AnalyticsReaderServices
{
    /// <summary>
    /// Registers the readers the report datasets resolve (<see cref="RangeAnalyticsReader"/>,
    /// <see cref="InsulinDeliveryReader"/>, <see cref="PunchCardReader"/>) over the collection's own
    /// repositories, with a loose mock for each one it does not hold. The collection supplies
    /// <c>IStatisticsService</c>, <see cref="TenantClockResolver"/> and <see cref="TimeProvider"/>.
    /// </summary>
    public static IServiceCollection AddAnalyticsReaders(this IServiceCollection services)
    {
        services.TryAddSingleton(Mock.Of<ISensorGlucoseRepository>());
        services.TryAddSingleton(Mock.Of<IBolusRepository>());
        services.TryAddSingleton(Mock.Of<ICarbIntakeRepository>());
        services.TryAddSingleton(Mock.Of<ITempBasalRepository>());
        services.TryAddSingleton(Mock.Of<IBasalInjectionRepository>());
        services.TryAddSingleton(Mock.Of<IPatientDeviceRepository>());
        services.TryAddSingleton(MockStateSpans.Empty().Object);
        services.TryAddSingleton(Mock.Of<IBasalSegmentService>());
        services.TryAddSingleton(Mock.Of<ITherapySettingsResolver>());
        services.TryAddSingleton(Mock.Of<IActiveProfileResolver>());
        services.TryAddSingleton(Mock.Of<ITargetRangeScheduleRepository>());
        services.TryAddSingleton<ILogger<RangeAnalyticsReader>>(NullLogger<RangeAnalyticsReader>.Instance);
        services.AddScoped<InsulinDeliveryReader>();
        services.AddScoped<RangeAnalyticsReader>();
        services.AddScoped<PunchCardReader>();
        return services;
    }
}
