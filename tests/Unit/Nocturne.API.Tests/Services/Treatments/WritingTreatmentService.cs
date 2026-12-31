using Nocturne.Core.Models.V4;
using Nocturne.API.Tests.TestDoubles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// An <see cref="ITreatmentService"/> whose writes go through a real <see cref="TreatmentDecomposer"/>
/// into the given repositories, for a consumer test that asserts on what was stored. Reads project
/// those repositories through <paramref name="contexts"/>; with none they serve nothing.
/// </summary>
internal static class WritingTreatmentService
{
    public static ITreatmentService Over(
        TreatmentDecomposer decomposer,
        ITempBasalRepository tempBasals,
        IBolusRepository boluses,
        ICarbIntakeRepository carbs,
        IBGCheckRepository bgChecks,
        INoteRepository notes,
        IDeviceEventRepository deviceEvents,
        IBolusCalculationRepository calculations,
        INocturneDbContextFactory? contexts = null,
        ITreatmentFoodService? foods = null,
        IDataEventSink<Treatment>? events = null,
        HiddenTreatmentCopies? hiddenCopies = null,
        OverlappingWrites? overlapping = null,
        Between? between = null,
        TreatmentTelling? telling = null,
        IServiceProvider? services = null)
    {
        IV4ToLegacyProjectionService projection = contexts is null
            ? new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups().AnswersSpanIdsPerId().AnswersProjectedSpansPerId().Object
            : new V4ToLegacyProjectionService(
                TestLegacyRepositories.Of(
                    boluses: boluses,
                    carbIntakes: carbs,
                    bgChecks: bgChecks,
                    notes: notes,
                    deviceEvents: deviceEvents,
                    tempBasals: tempBasals,
                    bolusCalculations: calculations),
                foods ?? Mock.Of<ITreatmentFoodService>(),
                contexts,
                NullLogger<V4ToLegacyProjectionService>.Instance);

        var store = new InterruptedStore(
            between,
            projection,
            decomposer,
            TestLegacyRepositories.Of(
                tempBasals: tempBasals,
                boluses: boluses,
                carbIntakes: carbs,
                bgChecks: bgChecks,
                notes: notes,
                deviceEvents: deviceEvents,
                bolusCalculations: calculations,
                profileActivations: new Mock<IProfileActivationRepository>().AnswersServedIdsPerKey<IProfileActivationRepository, ProfileActivation>().Object),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);

        events ??= Mock.Of<IDataEventSink<Treatment>>();
        return new TreatmentService(
            store, decomposer, Mock.Of<ITreatmentCache>(), events,
            NullLogger<TreatmentService>.Instance,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            hiddenCopies: hiddenCopies,
            overlapping: overlapping,
            rowChanges: contexts is null
                ? null
                : new ServedRowChanges(
                    projection, events, services ?? TurnOfItsOwn(), NullLogger<ServedRowChanges>.Instance, overlapping, telling),
            telling: telling);
    }

    /// <summary>
    /// Services with a tenant no other test has. The writes of a tenant take turns in the whole process, and one that waits
    /// too long goes on without its turn (<see cref="ServedRowChanges"/>).
    /// </summary>
    public static IServiceProvider TurnOfItsOwn()
    {
        var tenant = SettableTenantAccessor.Resolved(Guid.CreateVersion7());
        return Mock.Of<IServiceProvider>(services => services.GetService(typeof(ITenantAccessor)) == tenant);
    }

    /// <summary>The store, in which <paramref name="between"/> runs before a create and after its read-back.</summary>
    private sealed class InterruptedStore(
        Between? between,
        IV4ToLegacyProjectionService projection,
        ITreatmentDecomposer decomposer,
        LegacyTreatmentRepositories repositories,
        IStateSpanService stateSpans,
        IWriteBackSentRecords sentRecords,
        ILogger<TreatmentReadService> logger)
        : TreatmentReadService(projection, decomposer, repositories, stateSpans, sentRecords, logger), ITreatmentStore
    {
        async Task<BulkWrite<Treatment>> ITreatmentStore.CreateAsync(
            IReadOnlyList<Treatment> treatments, WriteOrigin origin, CancellationToken ct,
            ICollection<StoredTreatment>? stored, TreatmentWriteMode mode)
        {
            if (between is not null)
                await between.ReachedAsync(WriteStep.BeforeItIsStored);
            return await CreateAsync(treatments, origin, ct, stored, mode);
        }

        async Task<ServedByRows> ITreatmentStore.ReadServedRowsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct)
        {
            var read = await ReadServedRowsAsync(rows, ct);
            if (between is not null)
                await between.ReachedAsync(WriteStep.AfterTheCorrectionRead);
            return read;
        }

        async Task<TreatmentReadBack> ITreatmentStore.ReadBackAsync(IReadOnlyList<StoredTreatment> stored, CancellationToken ct)
        {
            var read = await ReadBackAsync(stored, ct);
            if (between is not null)
                await between.ReachedAsync(WriteStep.AfterTheReadBack);
            return read;
        }
    }
}
