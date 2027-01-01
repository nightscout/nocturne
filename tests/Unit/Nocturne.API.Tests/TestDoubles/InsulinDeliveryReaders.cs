using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.TestDoubles;

internal static class InsulinDeliveryReaders
{
    public static InsulinDeliveryReader OverFactory(Nocturne.Infrastructure.Data.Services.INocturneDbContextFactory factory) =>
        Over(tempBasals: new Nocturne.Infrastructure.Data.Repositories.V4.TempBasalRepository(
            factory,
            Mock.Of<Nocturne.Core.Contracts.Infrastructure.IDuplicateLinker>(),
            Mock.Of<Nocturne.Core.Contracts.Audit.IAuditContext>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Nocturne.Infrastructure.Data.Repositories.V4.TempBasalRepository>.Instance));

    public static InsulinDeliveryReader Over(
        ITempBasalRepository? tempBasals = null,
        IBasalInjectionRepository? basalInjections = null,
        TimeProvider? time = null,
        IBolusRepository? boluses = null,
        IStateSpanRepository? stateSpans = null,
        IBasalSegmentService? basalSegments = null,
        ICategoryReadContext? readContext = null,
        IPumpSnapshotRepository? pumpSnapshots = null) =>
        new(
            boluses ?? Mock.Of<IBolusRepository>(),
            Mock.Of<ICarbIntakeRepository>(),
            tempBasals ?? Mock.Of<ITempBasalRepository>(),
            basalInjections ?? Mock.Of<IBasalInjectionRepository>(),
            stateSpans ?? MockStateSpans.Empty().Object,
            pumpSnapshots ?? Mock.Of<IPumpSnapshotRepository>(),
            basalSegments ?? MockBasalSegments.None().Object,
            ExtendedBolusSchedules.Of(basalSegments ?? MockBasalSegments.None().Object, stateSpans),
            new StatisticsService(time ?? TimeProvider.System),
            readContext ?? new CategoryReadContext(),
            time ?? TimeProvider.System);
}
