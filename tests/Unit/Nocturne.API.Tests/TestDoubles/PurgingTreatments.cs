using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>A treatment service that runs a source's purge and tells no one of it.</summary>
internal static class PurgingTreatments
{
    public static ITreatmentService Service
    {
        get
        {
            var treatments = new Mock<ITreatmentService>();
            treatments
                .Setup(t => t.AnnouncingPurgeAsync(
                    It.IsAny<DateTime>(), It.IsAny<Func<DateTime, DateTime, Task<ILookup<Type, Guid>>>>(), It.IsAny<Func<Task<SourcePurgeResult>>>(),
                    It.IsAny<Func<SourcePurgeResult, long>>(), It.IsAny<CancellationToken>()))
                .Returns((DateTime _, Func<DateTime, DateTime, Task<ILookup<Type, Guid>>> _, Func<Task<SourcePurgeResult>> purge,
                    Func<SourcePurgeResult, long> _, CancellationToken _) => purge());
            return treatments.Object;
        }
    }
}
