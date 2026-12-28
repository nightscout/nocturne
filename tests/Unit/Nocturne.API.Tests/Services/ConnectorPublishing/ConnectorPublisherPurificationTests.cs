using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Audit;
using Nocturne.Core.Contracts.Treatments;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// A connector's v4-native records (notes, device events) and the writes that do not reach a record service (state
/// spans, connector food entries) are purified once by the publisher, as 15.0.9's storage adapters purify what any
/// writer stores. The legacy-shaped writes are tested beside their services (<c>TreatmentStoragePurificationTests</c>,
/// <c>EntryStoragePurificationTests</c>, <c>DeviceStatusStoragePurificationTests</c>,
/// <c>ProfileStoragePurificationTests</c>).
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorPublisherPurificationTests
{
    private const string Markup = "<script>x</script>Name";
    private const string NotMarkup = "BG < 70 & falling";

    public static TheoryData<string, string> Texts => new()
    {
        { Markup, "Name" },
        { NotMarkup, NotMarkup },
    };

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_note_is_stored_purified(string sent, string stored)
    {
        var written = new List<Note>();
        var notes = new Mock<INoteRepository>();
        notes
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<Note>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<Note> batch, WriteOrigin _, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync((IEnumerable<Note> batch, WriteOrigin _, CancellationToken _) => new BulkWrite<Note>([.. batch], 0));

        (await PurifyingMetadataPublisher.Create(notes: notes.Object).PublishNotesAsync(
            [new Note { Text = sent }], "test-source", WriteOrigin.Backfill)).Should().BeTrue();

        written.Should().ContainSingle().Which.Text.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_device_event_is_stored_purified(string sent, string stored)
    {
        var written = new List<DeviceEvent>();
        var events = new Mock<IDeviceEventRepository>();
        events
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<DeviceEvent> batch, WriteOrigin _, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync((IEnumerable<DeviceEvent> batch, WriteOrigin _, CancellationToken _) => new BulkWrite<DeviceEvent>([.. batch], 0));
        var publisher = new DevicePublisher(
            Mock.Of<IDeviceStatusService>(), events.Object, Mock.Of<IPatientDeviceStamper>(), Mock.Of<IPatientDeviceHistory>(), Mock.Of<IPrimaryCgm>(),
            new AuditContext(), Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPatientDeviceRepository>(),
            Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IUploaderSnapshotRepository>(), Mock.Of<ITreatmentService>(), Mock.Of<IDecomposedDeviceStatusKeys>(), TimeProvider.System, new InMemoryConnectorStateStore(), new PublishSkipTally(),
            new SettableTenantAccessor(), PurifyingMetadataPublisher.Processing, NullLogger<DevicePublisher>.Instance);

        (await publisher.PublishDeviceEventsAsync(
            [new DeviceEvent { EventType = DeviceEventType.SiteChange, Notes = sent }], "test-source", WriteOrigin.Backfill))
            .Should().BeTrue();

        written.Should().ContainSingle().Which.Notes.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_state_span_is_stored_purified(string sent, string stored)
    {
        var written = new List<StateSpan>();
        var spans = new Mock<IStateSpanService>();
        spans
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((StateSpan span, WriteOrigin _, CancellationToken _) => written.Add(span))
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) => span);

        (await PurifyingMetadataPublisher.Create(stateSpans: spans.Object).PublishStateSpansAsync(
            [new StateSpan
            {
                Category = StateSpanCategory.Override,
                State = sent,
                StartTimestamp = DateTime.UtcNow,
                Metadata = new Dictionary<string, object> { ["reason"] = sent },
            }],
            "test-source", WriteOrigin.Live)).Should().BeTrue();

        written.Should().ContainSingle().Which.Should().Match<StateSpan>(
            s => s.State == stored && (string)s.Metadata!["reason"] == stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_system_event_is_stored_purified(string sent, string stored)
    {
        var written = new List<SystemEvent>();
        var events = new Mock<ISystemEventRepository>();
        events
            .Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<SystemEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<SystemEvent> batch, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync(1);

        (await PurifyingMetadataPublisher.Create(systemEvents: events.Object).PublishSystemEventsAsync(
            [new SystemEvent { Description = sent }], "test-source", WriteOrigin.Backfill)).Should().BeTrue();

        written.Should().ContainSingle().Which.Description.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_sleep_session_is_stored_purified(string sent, string stored)
    {
        var written = new List<SleepSession>();
        var sleep = new Mock<ISleepService>();
        sleep
            .Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .Callback((SleepSession session, CancellationToken _) => written.Add(session))
            .ReturnsAsync((SleepSession session, CancellationToken _) => session);

        (await PurifyingMetadataPublisher.Create(sleep: sleep.Object).PublishSleepSessionsAsync(
            [new SleepSession { Timezone = sent }], "test-source")).Should().BeTrue();

        written.Should().ContainSingle().Which.Timezone.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_profile_activation_is_stored_purified(string sent, string stored)
    {
        await using var context = TestDbContextFactory.CreateInMemoryContext();
        context.TenantId = TestTenantCache.DefaultTenantId;

        (await PurifyingMetadataPublisher.Create(activationContext: context).PublishProfileActivationsAsync(
            [new ProfileActivation { SyncIdentifier = "p-1", StartTimestamp = DateTime.UtcNow, BaseProfileName = sent, EnteredBy = sent }],
            "test-source", WriteOrigin.Live)).Should().BeTrue();

        var activation = await context.ProfileActivations.SingleAsync();
        activation.BaseProfileName.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_patient_device_is_stored_purified(string sent, string stored)
    {
        var written = new List<PatientDevice>();
        var devices = new Mock<IPatientDeviceRepository>();
        devices
            .Setup(r => r.CreateAsync(It.IsAny<PatientDevice>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((PatientDevice device, WriteOrigin _, CancellationToken _) => written.Add(device))
            .ReturnsAsync((PatientDevice device, WriteOrigin _, CancellationToken _) => device);
        var publisher = new DevicePublisher(
            Mock.Of<IDeviceStatusService>(), Mock.Of<IDeviceEventRepository>(), Mock.Of<IPatientDeviceStamper>(), Mock.Of<IPatientDeviceHistory>(h => h.ExplainAsync(It.IsAny<PatientDevice?>(), It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()) == Task.FromResult(true)), Mock.Of<IPrimaryCgm>(),
            new AuditContext(), Mock.Of<IApsSnapshotRepository>(), devices.Object,
            Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IUploaderSnapshotRepository>(), Mock.Of<ITreatmentService>(), Mock.Of<IDecomposedDeviceStatusKeys>(), TimeProvider.System, new InMemoryConnectorStateStore(), new PublishSkipTally(),
            new SettableTenantAccessor(), PurifyingMetadataPublisher.Processing, NullLogger<DevicePublisher>.Instance);

        (await publisher.PublishPatientDevicesAsync(
            [new PatientDevice { Id = Guid.NewGuid(), Model = sent, Notes = sent }], "test-source", WriteOrigin.Backfill))
            .Should().BeTrue();

        written.Should().ContainSingle().Which.Should().Match<PatientDevice>(d => d.Model == stored && d.Notes == stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_food_entry_is_stored_purified(string sent, string stored)
    {
        var imported = new List<ConnectorFoodEntryImport>();
        var entries = new Mock<IConnectorFoodEntryService>();
        entries
            .Setup(s => s.ImportAsync(It.IsAny<string?>(), It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<CancellationToken>()))
            .Callback((string? _, IEnumerable<ConnectorFoodEntryImport> batch, CancellationToken _) => imported.AddRange(batch))
            .ReturnsAsync([]);

        (await PurifyingMetadataPublisher.Create(connectorFoodEntries: entries.Object).PublishConnectorFoodEntriesAsync(
            [new ConnectorFoodEntryImport { ConnectorSource = "test-source", MealName = sent, ServingDescription = sent }],
            "test-source", WriteOrigin.Backfill)).Should().NotBeNull();

        imported.Should().ContainSingle().Which.Should().Match<ConnectorFoodEntryImport>(
            e => e.MealName == stored && e.ServingDescription == stored);
    }
}
