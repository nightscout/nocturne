using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Services.ConnectorPublishing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// <see cref="TreatmentService"/> and <see cref="FoodService"/> purify what they create or import, so the Nightscout
/// migration and a connector's publisher store free text as 15.0.9's storage purifier does. See
/// <see cref="Profiles.ProfileStoragePurificationTests"/> for profiles.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentStoragePurificationTests
{
    private const string Markup = "<script>x</script>Name";
    private const string NotMarkup = "BG < 70 & falling";

    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    public static TheoryData<string, string> Texts => new()
    {
        { Markup, "Name" },
        { NotMarkup, NotMarkup },
    };

    private static (TreatmentService Service, List<Treatment> Written) Treatments() => Treatments(out _);

    private static (TreatmentService Service, List<Treatment> Written) Treatments(
        out Mock<ITreatmentDecomposer> decomposer, Action? onWrite = null)
    {
        var written = new List<Treatment>();
        var store = new Mock<ITreatmentStore>();
        store
            .Setup(s => s.CreateAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback((IReadOnlyList<Treatment> batch, WriteOrigin _, CancellationToken _, ICollection<StoredTreatment>? _, TreatmentWriteMode _) =>
            {
                written.AddRange(batch);
                onWrite?.Invoke();
            })
            .ReturnsAsync((IReadOnlyList<Treatment> batch, WriteOrigin _, CancellationToken _, ICollection<StoredTreatment>? _, TreatmentWriteMode _) =>
                new BulkWrite<Treatment>(batch, 0));
        decomposer = new Mock<ITreatmentDecomposer>();
        decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition?>()))
            .Callback((IReadOnlyList<Treatment> batch, WriteOrigin _, CancellationToken _, TreatmentDecomposition? _) =>
            {
                written.AddRange(batch);
                onWrite?.Invoke();
            })
            .ReturnsAsync(new TreatmentDecomposition());
        decomposer
            .Setup(d => d.ResolveStoredIdentitiesAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Treatment>());
        var service = new TreatmentService(
            store.Object, decomposer.Object, Mock.Of<ITreatmentCache>(), Mock.Of<IDataEventSink<Treatment>>(),
            NullLogger<TreatmentService>.Instance, Processing);
        return (service, written);
    }

    private static TreatmentPublisher PublisherOver(TreatmentService service) =>
        new(
            service,
            TestLegacyRepositories.Of(),
            Mock.Of<IBasalInjectionRepository>(),
            Mock.Of<IPatientInsulinRepository>(),
            Mock.Of<IBasalRateResolver>(),
            new ScheduleConvention(),
            Mock.Of<IPatientDeviceStamper>(),
            TestAuditHorizon.NeverPurged(),
            new AuditContext(),
            new PublishSkipTally(),
            new SettableTenantAccessor(),
            Processing,
            NullLogger<TreatmentPublisher>.Instance);

    private static Treatment NewTreatment(string text) =>
        new() { Id = "t1", EventType = "Note", Mills = 1770000000000, Notes = text, EnteredBy = text };

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_migrated_treatment_is_stored_purified(string sent, string stored)
    {
        var (service, written) = Treatments();

        await service.ImportTreatmentsAsync([NewTreatment(sent)]);

        written.Should().ContainSingle().Which.Should().Match<Treatment>(t => t.Notes == stored && t.EnteredBy == stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_treatment_is_stored_purified(string sent, string stored)
    {
        var (service, written) = Treatments();
        var publisher = PublisherOver(service);

        (await publisher.PublishTreatmentsAsync([NewTreatment(sent)], "test-source", WriteOrigin.Backfill)).Should().BeTrue();

        written.Should().ContainSingle().Which.Should().Match<Treatment>(t => t.Notes == stored && t.EnteredBy == stored);
    }

    [Fact]
    public async Task A_connector_treatment_is_fingerprinted_as_sent_and_stored_purified()
    {
        string? fingerprint = null;
        var (service, written) = Treatments(
            out _, onWrite: () => UpstreamFingerprintScope.TryGet("test-source", "t1", out fingerprint));

        (await PublisherOver(service).PublishTreatmentsAsync([NewTreatment(Markup)], "test-source", WriteOrigin.Backfill))
            .Should().BeTrue();

        var stored = written.Should().ContainSingle().Subject;
        stored.Notes.Should().Be("Name");
        fingerprint.Should().Be(TreatmentDecomposer.UpstreamFingerprint(NewTreatment(Markup)))
            .And.NotBe(TreatmentDecomposer.UpstreamFingerprint(stored));
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_temporary_target_republished_with_new_text_is_stored_purified(string sent, string stored)
    {
        var (service, _) = Treatments(out var decomposer);
        IReadOnlyList<Treatment>? republished = null;
        decomposer
            .Setup(d => d.SelectForRepublishAsync("test-source", It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyList<Treatment> batch, CancellationToken _) => new TreatmentRepublish([], batch));
        decomposer
            .Setup(d => d.RepublishSpansAsync(
                "test-source", It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((string _, IReadOnlyList<Treatment> batch, WriteOrigin _, CancellationToken _) => republished = batch)
            .ReturnsAsync([]);

        var count = await PublisherOver(service).PublishRecentTreatmentsAsync(
            [new Treatment { Id = "t1", EventType = "Temporary Target", Mills = 1770000000000, Reason = sent, Notes = sent }],
            "test-source", WriteOrigin.Live);

        count.Should().Be(1);
        republished.Should().ContainSingle().Which.Should().Match<Treatment>(t => t.Reason == stored && t.Notes == stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_migrated_food_and_a_connector_food_are_stored_purified(string sent, string stored)
    {
        var written = new List<Food>();
        var repository = new Mock<IFoodRepository>();
        repository
            .Setup(r => r.GetStoredIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, bool>());
        repository
            .Setup(r => r.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Food> foods, WriteOrigin _, CancellationToken _) =>
            {
                var batch = foods.ToList();
                written.AddRange(batch);
                return batch;
            });
        var service = new FoodService(
            repository.Object, Processing, Mock.Of<IDataEventSink<Food>>(), new AuditContext(), NullLogger<FoodService>.Instance);

        await service.ImportFoodAsync([new Food { Id = "f1", Name = sent, Category = sent }]);
        (await PurifyingMetadataPublisher.Create(foods: service).PublishFoodAsync(
            [new Food { Id = "f2", Name = sent, Category = sent }], "test-source", WriteOrigin.Live)).Should().BeTrue();

        written.Should().HaveCount(2).And.OnlyContain(f => f.Name == stored && f.Category == stored);
    }
}
