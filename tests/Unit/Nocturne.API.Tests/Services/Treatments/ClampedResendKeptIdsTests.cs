using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A client id a hidden treatment keeps through a re-send goes upstream with it, as write-back replaces the whole
/// document, and is not answered to the writer, whose history clamp hides the treatment.
/// </summary>
[Trait("Category", "Unit")]
public class ClampedResendKeptIdsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_kept_client_id_is_announced_and_answered_to_an_unclamped_writer_only(bool clamped)
    {
        var decomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
        decomposer
            .Setup(d => d.SettleSyncIdentifiersAsync(It.IsAny<IReadOnlyList<Treatment>>(), clamped, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Treatment> sent, bool _, CancellationToken _) =>
            {
                var ids = TreatmentClientId.AllOf(sent[0]);
                (sent[0].AdditionalProperties ??= [])[TreatmentClientId.Field] = "kept";
                return new Dictionary<Treatment, IReadOnlyList<string?>> { [sent[0]] = ids };
            });
        var store = new Mock<ITreatmentStore>();
        store
            .Setup(s => s.CreateAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .ReturnsAsync((IReadOnlyList<Treatment> sent, WriteOrigin _, CancellationToken _, ICollection<StoredTreatment>? stored, TreatmentWriteMode _) =>
            {
                stored!.Add(new StoredTreatment.Unnamed(sent[0]) { Updated = true });
                return new BulkWrite<Treatment>([.. sent], 0);
            });
        var announced = new List<string>();
        var events = new Mock<IDataEventSink<Treatment>>();
        events
            .Setup(e => e.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback((Treatment t, CancellationToken _) => announced.Add(JsonSerializer.Serialize(t)));
        await using var provider = new ServiceCollection()
            .AddScoped<ICategoryReadContext>(_ => new CategoryReadContext())
            .AddSingleton(Mock.Of<ITenantAccessor>())
            .AddSingleton(store.Object)
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (clamped)
            services.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        var service = new TreatmentService(
            store.Object, decomposer.Object, Mock.Of<ITreatmentCache>(), events.Object, NullLogger<TreatmentService>.Instance,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), services: services);

        var answer = await service.CreateV1TreatmentsAsync(
            [new Treatment { SyncIdentifier = "s1", EventType = "Correction Bolus", Insulin = 2, Mills = 1_790_000_000_000 }]);

        announced.Should().ContainSingle().Which.Should().Contain("\"kept\"");
        TreatmentClientId.Of(answer.Single()).Should().Be(clamped ? null : "kept");
    }
}
