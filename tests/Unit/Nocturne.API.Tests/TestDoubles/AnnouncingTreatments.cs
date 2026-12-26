using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>A treatment service that runs a write of rows and tells no one of it.</summary>
internal static class AnnouncingTreatments
{
    public static ITreatmentService Service
    {
        get
        {
            var treatments = new Mock<ITreatmentService>();
            treatments.Setup(t => t.AnnouncingRowsAsync(
                    It.IsAny<Type>(), It.IsAny<Func<Task<IReadOnlyCollection<Guid>>>>(), It.IsAny<Func<Task<It.IsAnyType>>>(),
                    It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(new InvocationFunc(call => ((Delegate)call.Arguments[2]!).DynamicInvoke()!));
            return treatments.Object;
        }
    }
}
