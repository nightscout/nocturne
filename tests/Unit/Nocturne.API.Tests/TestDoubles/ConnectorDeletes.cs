using Moq;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>An <see cref="ITreatmentService"/> that runs the deletes a connector gives it, and sends nothing of them.</summary>
internal static class ConnectorDeletes
{
    public static Mock<ITreatmentService> RunsConnectorDeletes(this Mock<ITreatmentService> service)
    {
        service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<bool>>>())).Returns((Func<Task<bool>> delete) => delete());
        service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<int>>>())).Returns((Func<Task<int>> delete) => delete());
        return service;
    }
}
