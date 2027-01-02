using Moq;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>An <see cref="ITreatmentService"/> that runs the deletes and changes a connector gives it, and sends nothing of them.</summary>
internal static class ConnectorWrites
{
    public static Mock<ITreatmentService> RunsConnectorWrites(
        this Mock<ITreatmentService> service, Action<IEnumerable<IV4Record>>? changed = null)
    {
        service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<bool>>>())).Returns((Func<Task<bool>> delete) => delete());
        service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<int>>>())).Returns((Func<Task<int>> delete) => delete());
        service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<IReadOnlyList<CopiedRow>>>>()))
            .Returns((Func<Task<IReadOnlyList<CopiedRow>>> delete) => delete());
        service.Setup(s => s.WritingByConnectorAsync(It.IsAny<Func<Task<bool>>>())).Returns((Func<Task<bool>> change) => change());
        service.Setup(s => s.WritingByConnectorAsync(It.IsAny<Func<Task<int>>>())).Returns((Func<Task<int>> change) => change());
        service.Setup(s => s.WritingByConnectorAsync(It.IsAny<Func<Task<BulkWrite<DeviceStatus>>>>()))
            .Returns((Func<Task<BulkWrite<DeviceStatus>>> change) => change());
        service.Setup(s => s.SendActivitiesDeletedByConnectorAsync(It.IsAny<IReadOnlyCollection<RowOfDelete>>())).Returns(Task.CompletedTask);
        Withdrawing<CarbIntake>();
        Withdrawing<Note>();
        Changing<Bolus>();
        Changing<BasalInjection>();
        Changing<CarbIntake>();
        Changing<TempBasal>();
        Changing<BolusCalculation>();
        return service;

        void Withdrawing<T>() where T : class, IV4Record =>
            service.Setup(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<IReadOnlyList<T>>>>()))
                .Returns((Func<Task<IReadOnlyList<T>>> delete) => delete());

        void Changing<T>() where T : class, IV4Record
        {
            service.Setup(s => s.SendChangedByConnectorAsync(It.IsAny<IReadOnlyCollection<T>>()))
                .Callback((IReadOnlyCollection<T> rows) => changed?.Invoke(rows))
                .Returns(Task.CompletedTask);
            service.Setup(s => s.ChangingByConnectorAsync(It.IsAny<Func<Task<IReadOnlyCollection<Guid>>>>(), It.IsAny<Func<Task<BulkWrite<T>>>>()))
                .Returns((Func<Task<IReadOnlyCollection<Guid>>> _, Func<Task<BulkWrite<T>>> change) =>
                    CommittedWrite.HandingOnAsync(change, rows =>
                    {
                        changed?.Invoke(rows.Updated);
                        return Task.CompletedTask;
                    }));
        }
    }
}
