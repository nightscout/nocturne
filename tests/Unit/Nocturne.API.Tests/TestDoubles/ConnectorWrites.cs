using Moq;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>An <see cref="ITreatmentService"/> that runs the deletes and changes a connector gives it, and sends nothing of them.</summary>
internal static class ConnectorWrites
{
    public static Mock<ITreatmentService> RunsConnectorWrites(this Mock<ITreatmentService> service)
    {
        service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<bool>>>())).Returns((Func<Task<bool>> delete) => delete());
        service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<int>>>())).Returns((Func<Task<int>> delete) => delete());
        Changing<Bolus>();
        Changing<CarbIntake>();
        return service;

        void Changing<T>() where T : class, IV4Record =>
            service.Setup(s => s.ChangingByConnectorAsync(It.IsAny<Func<Task<IReadOnlyCollection<Guid>>>>(), It.IsAny<Func<Task<IReadOnlyList<T>>>>()))
                .Returns((Func<Task<IReadOnlyCollection<Guid>>> _, Func<Task<IReadOnlyList<T>>> change) => change());
    }
}
