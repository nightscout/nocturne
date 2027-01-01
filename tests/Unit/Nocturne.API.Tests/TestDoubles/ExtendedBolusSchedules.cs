using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.TestDoubles;

internal static class ExtendedBolusSchedules
{
    /// <summary>The rates of <paramref name="segments"/>, for a share as for any other reader.</summary>
    public static IExtendedBolusSchedule Of(IBasalSegmentService segments, IStateSpanRepository? stateSpans = null) =>
        new ExtendedBolusSchedule(
            segments,
            stateSpans ?? MockStateSpans.Empty().Object,
            new CategoryReadContext(),
            Mock.Of<ITenantAccessor>(),
            Mock.Of<IServiceProvider>());

    public static IExtendedBolusSchedule None() => Of(MockBasalSegments.None().Object);
}
