using Moq;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>A treatment service that runs a write of foods and tells no one.</summary>
internal static class UnannouncedFoods
{
    public static ITreatmentService Create()
    {
        var treatments = new Mock<ITreatmentService>();
        treatments
            .Setup(t => t.AnnouncingFoodsAsync(
                It.IsAny<Func<Task<IReadOnlyCollection<Guid>>>>(), It.IsAny<Func<Task<AcceptMatchOutcome>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<Task<IReadOnlyCollection<Guid>>> _, Func<Task<AcceptMatchOutcome>> write, CancellationToken _) => write());
        return treatments.Object;
    }
}
