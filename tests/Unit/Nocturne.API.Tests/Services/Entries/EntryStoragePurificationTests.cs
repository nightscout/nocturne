using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Legacy;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// <see cref="EntryService"/> purifies the entries it creates or imports, so the Nightscout migration and a
/// connector's publisher store free text as 15.0.9's storage purifier does. See
/// <see cref="Profiles.ProfileStoragePurificationTests"/> for profiles.
/// </summary>
[Trait("Category", "Unit")]
public class EntryStoragePurificationTests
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

    private static (EntryService Service, List<Entry> Written) Entries()
    {
        var written = new List<Entry>();
        var decomposer = new Mock<IEntryDecomposer>();
        decomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Entry> batch, WriteOrigin _, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync(new InvalidatingDecomposition<Entry>());
        decomposer
            .Setup(d => d.ImportSeededAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Entry> batch, CancellationToken _) => written.AddRange(batch))
            .Returns(Task.CompletedTask);
        var service = new EntryService(
            Mock.Of<IEntryStore>(), decomposer.Object, Mock.Of<IEntryCache>(), Processing, TimeProvider.System, NullLogger<EntryService>.Instance);
        return (service, written);
    }

    private static Entry NewEntry(string text) => new() { Id = "e1", Type = "sgv", Sgv = 100, Mills = 1770000000000, Device = text, Notes = text };

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_migrated_entry_is_stored_purified(string sent, string stored)
    {
        var (service, written) = Entries();

        await service.ImportEntriesAsync([NewEntry(sent)]);

        written.Should().ContainSingle().Which.Should().Match<Entry>(e => e.Device == stored && e.Notes == stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_seeded_entry_is_stored_purified(string sent, string stored)
    {
        var (service, written) = Entries();

        await service.ImportSeededEntriesAsync([NewEntry(sent)]);

        written.Should().ContainSingle().Which.Notes.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_entry_is_stored_purified(string sent, string stored)
    {
        var (service, written) = Entries();
        var publisher = new GlucosePublisher(
            service, Mock.Of<IDecomposedEntryKeys>(), new WithdrawnReadings(Mock.Of<IDecomposedEntryKeys>(), NullLogger<WithdrawnReadings>.Instance),
            Mock.Of<ISensorGlucoseRepository>(), Mock.Of<IMeterGlucoseRepository>(),
            Mock.Of<ICalibrationRepository>(), Mock.Of<IPatientDeviceStamper>(), new AuditContext(), new PublishSkipTally(),
            new SettableTenantAccessor(), Processing, TimeProvider.System, Mock.Of<IRejectedUploadRecorder>(), NullLogger<GlucosePublisher>.Instance);

        (await publisher.PublishEntriesAsync([NewEntry(sent)], "test-source", WriteOrigin.Backfill)).Should().BeTrue();

        written.Should().ContainSingle().Which.Should().Match<Entry>(e => e.Device == stored && e.Notes == stored);
    }

    [Fact]
    public async Task An_entry_upload_purifies_what_it_sends_and_not_the_stored_entry_it_merges_onto()
    {
        var written = new List<Entry>();
        var decomposer = new Mock<IEntryDecomposer>();
        decomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Entry> batch, WriteOrigin _, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync(new InvalidatingDecomposition<Entry>());
        var store = new Mock<IEntryStore>();
        var stored = new Entry { Id = "e1", Type = "sgv", Sgv = 100, Mills = 1770000000000, Device = "<font>kept</font>" };
        store
            .Setup(s => s.CheckDuplicatesAsync(It.IsAny<IReadOnlyList<EntryDuplicateProbe>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StoredEntryMatch(stored, "e1")]);
        var service = new EntryService(
            store.Object, decomposer.Object, Mock.Of<IEntryCache>(), Processing, TimeProvider.System, NullLogger<EntryService>.Instance);

        await service.UpsertUploadAsync(
            [new Entry { Id = "e1", Type = "sgv", Sgv = 100, Mills = 1770000000000, Notes = Markup }], "uploader");

        written.Should().ContainSingle().Which.Should().Match<Entry>(e => e.Notes == "Name" && e.Device == "<font>kept</font>");
    }
}
