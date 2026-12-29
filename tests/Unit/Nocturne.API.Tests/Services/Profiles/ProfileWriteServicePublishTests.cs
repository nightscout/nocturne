using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Npgsql;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// A profile write publishes each document once, after its last row is written, as a read then serves
/// it; a delete publishes the document as it was read before the delete.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileWriteServicePublishTests
{
    private const string Id = "5f8d0c1e8a7b4c3d9e5f0001";

    private readonly Mock<IProfileDecomposer> _decomposer = new();
    private readonly Mock<IProfileProjectionService> _projection = new();
    private readonly Mock<ITherapySettingsRepository> _therapySettings = new();
    private readonly RecordingDocumentChanges<Profile> _changes = new();
    private readonly Dictionary<string, Profile> _stored = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Profile> _readBack = new(StringComparer.Ordinal);

    public ProfileWriteServicePublishTests()
    {
        _projection
            .Setup(p => p.GetProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => _stored.GetValueOrDefault(id));
        _projection
            .Setup(p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => (IReadOnlyDictionary<string, Profile>)ids
                .Where(id => _readBack.ContainsKey(id) || _stored.ContainsKey(id))
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(id => id, id => _readBack.GetValueOrDefault(id) ?? _stored[id], StringComparer.Ordinal));
        _projection
            .Setup(p => p.GetStoredProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => _stored.GetValueOrDefault(id));
        _projection
            .Setup(p => p.GetStoredProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => (IReadOnlyDictionary<string, Profile>)ids
                .Where(_stored.ContainsKey)
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(id => id, id => _stored[id], StringComparer.Ordinal));
        _projection
            .Setup(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => (IReadOnlyDictionary<string, string>)ids
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(id => id, id => id, StringComparer.Ordinal));
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvalidatingDecomposition<Profile>());
    }

    private ProfileWriteService Service() => new(
        _decomposer.Object,
        _projection.Object,
        _therapySettings.Object,
        _changes,
        Mock.Of<IDataEventSink<Profile>>(),
        Mock.Of<IDocumentProcessingService>(),
        NullLogger<ProfileWriteService>.Instance);

    private static Profile Document(string id = Id, string defaultProfile = "Default") => new()
    {
        Id = id,
        DefaultProfile = defaultProfile,
        Store = new Dictionary<string, ProfileData> { [defaultProfile] = new() },
    };

    /// <summary>A document stored before the write, which a read then serves as it stands.</summary>
    private Profile Store(string id = Id) => _stored[id] = Document(id, "Served");

    /// <summary>A document no write stored before, which a read serves once the write has stored it.</summary>
    private Profile Fresh(string id = Id) => _readBack[id] = Document(id, "Served");

    /// <summary>What a read serves for a stored id once the write has replaced it: another document than <see cref="Store"/> held.</summary>
    private Profile Rewritten(string id = Id) => _readBack[id] = Document(id, "Written");

    [Fact]
    public async Task ACreate_PublishesTheDocumentAsAReadServesIt()
    {
        var served = Fresh();

        await Service().CreateProfilesAsync([Document()]);

        _changes.Created.Should().ContainSingle().Which.Should().BeSameAs(served);
        _changes.Updated.Should().BeEmpty();
        _changes.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task ABatch_IsReadBackInOneRead_NotADocumentAtATime()
    {
        string[] ids = ["5f8d0c1e8a7b4c3d9e5f0001", "5f8d0c1e8a7b4c3d9e5f0002", "5f8d0c1e8a7b4c3d9e5f0003"];
        var served = ids.Select(Fresh).ToList();

        await Service().CreateProfilesAsync(ids.Select(id => Document(id)).ToList());

        _changes.Created.Should().Equal(served);
        _projection.Verify(
            p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _projection.Verify(p => p.GetProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AReplace_WritesUnderTheStampItWasGiven_UnderTheIdsItWasSent()
    {
        var served = Fresh();

        await Service().ReplaceProfilesAsync([Document()], RemoteControlStamp.DocumentTime);

        _decomposer.Verify(d => d.ReplaceBatchAsync(
            It.Is<IReadOnlyList<Profile>>(p => p.Single().Id == Id), WriteOrigin.Live, RemoteControlStamp.DocumentTime, It.IsAny<CancellationToken>()), Times.Once);
        _projection.Verify(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _changes.Created.Should().ContainSingle().Which.Should().BeSameAs(served);
    }

    [Fact]
    public async Task ASupersededVersion_IsNeitherPublishedNorSentToTheEventSink()
    {
        var served = Fresh();
        var earlier = Document();
        var last = Document();
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddSuperseded(earlier);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var written = await service.CreateProfilesAsync([earlier, last]);

        written.Should().Equal(earlier, last);
        _changes.Created.Should().ContainSingle();
        events.Verify(e => e.OnCreatedAsync(
            It.Is<IReadOnlyList<Profile>>(items => items.Count == 1 && ReferenceEquals(items[0], served)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnUpdate_ReplacesTheDocumentTheIdResolvesTo()
    {
        const string served = "5f8d0c1e8a7b4c3d9e5f00ff";
        _projection
            .Setup(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { [served] = Id });

        await Service().UpdateProfileAsync(served, Document(served));

        _decomposer.Verify(d => d.ReplaceBatchAsync(
            It.Is<IReadOnlyList<Profile>>(p => p.Single().Id == Id), WriteOrigin.Live, RemoteControlStamp.Received, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACreate_WritesAsReceived_UnderTheIdTheDocumentItNamesIsStoredUnder()
    {
        const string served = "5f8d0c1e8a7b4c3d9e5f00ff";
        _projection
            .Setup(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { [served] = Id });

        await Service().CreateProfilesAsync([Document(served)]);

        _decomposer.Verify(d => d.ReplaceBatchAsync(
            It.Is<IReadOnlyList<Profile>>(p => p.Single().Id == Id), WriteOrigin.Live, RemoteControlStamp.Received, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACreateThatCannotBeReadBack_IsNotPublished()
    {
        await Service().CreateProfilesAsync([Document()]);

        _changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUpdate_PublishesTheDocumentAsAReadServesIt()
    {
        var served = Store();

        await Service().UpdateProfileAsync(Id, Document());

        _changes.Updated.Should().ContainSingle().Which.Should().BeSameAs(served);
        _changes.Created.Should().BeEmpty();
        _projection.Verify(p => p.GetStoredProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUpdate_AnswersTheDocumentItReadBackToPublishIt()
    {
        var served = Store();
        var sent = Document();

        var update = await Service().UpdateProfileAsync(Id, sent);

        update!.Saved.Should().BeSameAs(sent);
        update.ReadBack.Should().BeSameAs(served);
        _projection.Verify(
            p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        _projection.Verify(p => p.GetProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUpdateThatCannotBeReadBack_AnswersWhatItSavedAndNoReadBack()
    {
        var sent = Document();

        var update = await Service().UpdateProfileAsync(Id, sent);

        update!.Saved.Should().BeSameAs(sent);
        update.ReadBack.Should().BeNull();
    }

    [Fact]
    public async Task ACreateOfADocumentEveryStoreOfWhichWasRefused_IsNeitherAnnouncedNorReadBackNorWarnedOf()
    {
        const string refusedId = "5f8d0c1e8a7b4c3d9e5f0002";
        var served = Fresh();
        var refused = Document(refusedId);
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddRefused(refused);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);
        var events = new Mock<IDataEventSink<Profile>>();
        var logger = new ListLogger<ProfileWriteService>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), logger);
        var sent = Document();

        var written = await service.CreateProfilesAsync([sent, refused]);

        events.Verify(
            e => e.OnCreatedAsync(It.Is<IReadOnlyList<Profile>>(p => p.Single() == served), It.IsAny<CancellationToken>()), Times.Once);
        _projection.Verify(
            p => p.GetProfilesByIdAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.Single() == Id), It.IsAny<CancellationToken>()),
            Times.Once);
        _changes.Created.Should().ContainSingle().Which.Should().BeSameAs(served);
        logger.Warnings.Should().BeEmpty();
        written.Should().Equal(sent, refused);
        written.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task ACreateOfOnlyRefusedDocuments_AnnouncesAndPublishesNothing()
    {
        var refused = Document();
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddRefused(refused);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        await service.CreateProfilesAsync([refused]);

        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
        _projection.Verify(
            p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUpdateOfADocumentEveryStoreOfWhichWasRefused_AnswersNothingAndPublishesNothing()
    {
        Store();
        var sent = Document();
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddRefused(sent);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);

        (await Service().UpdateProfileAsync(Id, sent)).Should().BeNull();

        _changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUpdateOfAnInvalidDocument_SettlesAsACreateDoes_PublishingTheDeleteAndNoUpdate()
    {
        var stored = Store();
        var sent = Document();
        sent.IsValid = false;
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddInvalidated(sent);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var update = await service.UpdateProfileAsync(Id, sent);

        update!.Saved.Should().BeSameAs(sent);
        update.ReadBack.Should().BeNull();
        _changes.Deleted.Should().ContainSingle().Which.Should().BeSameAs(stored);
        _changes.Updated.Should().BeEmpty();
        _changes.Created.Should().BeEmpty();
        events.Verify(e => e.OnDeletedAsync(null, It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnUpdatedAsync(It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUpdateOfAnInvalidDocumentUnderAServedId_PublishesTheDeleteOfTheDocumentTheIdResolvesTo()
    {
        const string served = "5f8d0c1e8a7b4c3d9e5f0002";
        var stored = Store();
        var sent = Document(served);
        sent.IsValid = false;
        _projection
            .Setup(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>(StringComparer.Ordinal) { [served] = Id });
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddInvalidated(sent);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);

        await Service().UpdateProfileAsync(served, sent);

        sent.Id.Should().Be(Id);
        _changes.Deleted.Should().ContainSingle().Which.Should().BeSameAs(stored);
        _changes.Updated.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpdateOfADocumentWithNoStoreToWrite_WritesPublishesAndAnnouncesNothing(bool switchStoresOnly)
    {
        Store();
        var sent = Document();
        sent.Store = switchStoresOnly
            ? new Dictionary<string, ProfileData> { ["Default@@@@@1700000000000"] = new() }
            : new Dictionary<string, ProfileData>();
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var update = await service.UpdateProfileAsync(Id, sent);

        update!.NothingToWrite.Should().BeTrue();
        _decomposer.VerifyNoOtherCalls();
        _changes.Batches.Should().BeEmpty();
        events.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnUpdateWhoseStoreItsUserDeleted_PublishesTheDocumentAsStored_AndRaisesTheUpdateEvent()
    {
        var stored = _stored[Id] = new Profile
        {
            Id = Id,
            DefaultProfile = "Weekend",
            Store = new Dictionary<string, ProfileData> { ["Weekend"] = new() },
        };
        var sent = Document();
        sent.Store["Weekend"] = new ProfileData();
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var update = await service.UpdateProfileAsync(Id, sent);

        update.Should().NotBeNull();
        _changes.Updated.Should().ContainSingle().Which.Store.Keys.Should().Equal("Weekend");
        events.Verify(e => e.OnUpdatedAsync(stored, It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private (ProfileWriteService Service, Mock<IDataEventSink<Profile>> Events) ServiceWithEvents()
    {
        var events = new Mock<IDataEventSink<Profile>>();
        return (new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance), events);
    }

    [Fact]
    public async Task ACreateOfAStoredId_IsAnnouncedAndPublishedAsOneUpdate_OfTheDocumentAsStored()
    {
        Store();
        var stored = Rewritten();
        var (service, events) = ServiceWithEvents();

        await service.CreateProfilesAsync([Document()]);

        events.Verify(e => e.OnUpdatedAsync(stored, It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnUpdatedAsync(It.Is<Profile>(p => p.DefaultProfile == "Served"), It.IsAny<CancellationToken>()), Times.Never);
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
        events.Verify(e => e.OnCreatedAsync(It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
        _changes.Updated.Should().ContainSingle().Which.Should().BeSameAs(stored);
        _changes.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task ACreateOfANewId_IsAnnouncedAsACreate_OfTheDocumentAsStored()
    {
        var served = Fresh();
        var (service, events) = ServiceWithEvents();

        await service.CreateProfilesAsync([Document()]);

        events.Verify(e => e.OnCreatedAsync(
            It.Is<IReadOnlyList<Profile>>(items => items.Count == 1 && ReferenceEquals(items[0], served)),
            It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnUpdatedAsync(It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ABatchOfAStoredIdAndANewOne_AnnouncesAndPublishesEachInItsOwnForm()
    {
        const string newId = "5f8d0c1e8a7b4c3d9e5f0002";
        Store();
        var stored = Rewritten();
        var created = Fresh(newId);
        var (service, events) = ServiceWithEvents();

        await service.CreateProfilesAsync([Document(), Document(newId)]);

        events.Verify(e => e.OnUpdatedAsync(stored, It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnCreatedAsync(
            It.Is<IReadOnlyList<Profile>>(items => items.Count == 1 && ReferenceEquals(items[0], created)),
            It.IsAny<CancellationToken>()), Times.Once);
        _changes.Updated.Should().ContainSingle().Which.Should().BeSameAs(stored);
        _changes.Created.Should().ContainSingle().Which.Should().BeSameAs(created);
        _changes.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task AReplaceOfAStoredId_IsAnnouncedAsAnUpdate()
    {
        Store();
        var stored = Rewritten();
        var (service, events) = ServiceWithEvents();

        await service.ReplaceProfilesAsync([Document()], RemoteControlStamp.DocumentTime);

        events.Verify(e => e.OnUpdatedAsync(stored, It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUpdateOfAnIdNothingStored_IsAnnouncedAsACreate()
    {
        var served = Fresh();
        var (service, events) = ServiceWithEvents();

        await service.UpdateProfileAsync(Id, Document());

        events.Verify(e => e.OnCreatedAsync(
            It.Is<IReadOnlyList<Profile>>(items => items.Count == 1 && ReferenceEquals(items[0], served)),
            It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnUpdatedAsync(It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
        _changes.Created.Should().ContainSingle().Which.Should().BeSameAs(served);
    }

    [Fact]
    public async Task ADocumentThatCannotBeReadBack_IsNotAnnounced_WhetherCreatedOrUpdated()
    {
        const string newId = "5f8d0c1e8a7b4c3d9e5f0002";
        _stored[Id] = Document(Id, "Served");
        _projection
            .Setup(p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Profile>());
        var (service, events) = ServiceWithEvents();

        await service.CreateProfilesAsync([Document(), Document(newId)]);

        events.VerifyNoOtherCalls();
        _changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task ADelete_PublishesTheDocumentReadBeforeTheDelete()
    {
        var served = Store();
        _decomposer
            .Setup(d => d.DeleteDocumentAsync(Id, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback(() => _stored.Remove(Id))
            .ReturnsAsync(1);

        (await Service().DeleteProfileAsync(Id)).Should().BeTrue();

        _changes.Deleted.Should().ContainSingle().Which.Should().BeSameAs(served);
    }

    [Fact]
    public async Task ADeleteOfNothing_PublishesNothing()
    {
        (await Service().DeleteProfileAsync(Id)).Should().BeFalse();

        _changes.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task APrune_PublishesEachDocumentItDeleted_InOneChange()
    {
        string[] ids = ["5f8d0c1e8a7b4c3d9e5f0001", "5f8d0c1e8a7b4c3d9e5f0002", "5f8d0c1e8a7b4c3d9e5f0003"];
        foreach (var id in ids)
            Store(id);
        _therapySettings.Setup(t => t.GetDocumentIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ids);
        _decomposer
            .Setup(d => d.DeleteDocumentAsync(It.IsAny<string>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        (await Service().PruneProfilesAsync(keep: 1)).Should().Be(2);

        _changes.Deleted.Select(p => p.Id).Should().Equal(ids[1], ids[2]);
        _changes.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task APrune_ReadsTheDocumentsItDeletesInOneBatchedCall()
    {
        string[] ids = ["5f8d0c1e8a7b4c3d9e5f0001", "5f8d0c1e8a7b4c3d9e5f0002", "5f8d0c1e8a7b4c3d9e5f0003", "5f8d0c1e8a7b4c3d9e5f0004"];
        foreach (var id in ids)
            Store(id);
        _therapySettings.Setup(t => t.GetDocumentIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ids);
        _decomposer
            .Setup(d => d.DeleteDocumentAsync(It.IsAny<string>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        await Service().PruneProfilesAsync(keep: 1);

        _projection.Verify(
            p => p.GetStoredProfilesByIdAsync(
                It.Is<IReadOnlyCollection<string>>(asked => asked.SequenceEqual(ids.Skip(1))), It.IsAny<CancellationToken>()),
            Times.Once);
        _projection.Verify(p => p.GetStoredProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AWriteOfSeveralInvalidDocuments_ReadsTheStoredOnesInOneBatchedCall()
    {
        string[] ids = ["5f8d0c1e8a7b4c3d9e5f0002", "5f8d0c1e8a7b4c3d9e5f0003", "5f8d0c1e8a7b4c3d9e5f0004"];
        var invalid = ids.Select(id => { var document = Document(id); document.IsValid = false; return document; }).ToList();

        await Service().CreateProfilesAsync(invalid);

        _projection.Verify(
            p => p.GetStoredProfilesByIdAsync(
                It.Is<IReadOnlyCollection<string>>(asked => asked.SequenceEqual(ids)), It.IsAny<CancellationToken>()),
            Times.Once);
        _projection.Verify(p => p.GetStoredProfileByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACreateThatAlsoInvalidates_PublishesItsCreatesAndDeletesTogether()
    {
        const string invalidId = "5f8d0c1e8a7b4c3d9e5f0002";
        var served = Fresh();
        var stored = Store(invalidId);
        var invalid = Document(invalidId);
        invalid.IsValid = false;
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddInvalidated(invalid);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);

        await Service().CreateProfilesAsync([Document(), invalid]);

        _changes.Created.Should().ContainSingle().Which.Should().BeSameAs(served);
        _changes.Deleted.Should().ContainSingle().Which.Should().BeSameAs(stored);
    }

    [Fact]
    public async Task AConnectorInvalidDocumentUnderAServedId_PublishesTheDocumentTheDecomposerSettledOnAsDeleted()
    {
        const string served = "5f8d0c1e8a7b4c3d9e5f0002";
        var stored = Store();
        _stored[served] = stored;
        var sent = Document(served);
        sent.IsValid = false;
        var decomposition = new InvalidatingDecomposition<Profile>();
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                sent.Id = Id;
                decomposition.AddInvalidated(sent);
            })
            .ReturnsAsync(decomposition);
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var written = await service.ReplaceProfilesAsync([sent], RemoteControlStamp.DocumentTime);

        written.Invalidated.Should().ContainSingle().Which.Should().BeSameAs(sent);
        _changes.Deleted.Should().ContainSingle().Which.Should().BeSameAs(stored);
        events.Verify(e => e.OnDeletedAsync(null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACreateOfADocumentWithNoStoreToWrite_AnswersNothingAndWritesPublishesAndAnnouncesNothing(bool switchStoresOnly)
    {
        Store();
        var sent = Document();
        sent.Store = switchStoresOnly
            ? new Dictionary<string, ProfileData> { ["Default@@@@@1700000000000"] = new() }
            : new Dictionary<string, ProfileData>();
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var written = await service.CreateProfilesAsync([sent]);

        written.Should().BeEmpty();
        _changes.Batches.Should().BeEmpty();
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACreateOfAUserDeletedDocumentWithNoStoreToWrite_StaysInTheAnswerAsSkippedAndAnnouncesNothing()
    {
        var sent = Document();
        sent.Store = new Dictionary<string, ProfileData>();
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddRefused(sent);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var written = await service.CreateProfilesAsync([sent]);

        written.Should().Equal(sent);
        written.SkippedDeleted.Should().Be(1);
        _changes.Batches.Should().BeEmpty();
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACreateOfAnInvalidDocumentWithNoStoreToWrite_StillDeletesTheStoredDocument()
    {
        var stored = Store();
        var sent = Document();
        sent.IsValid = false;
        sent.Store = new Dictionary<string, ProfileData>();
        var decomposition = new InvalidatingDecomposition<Profile>();
        decomposition.AddInvalidated(sent);
        _decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);

        var written = await Service().CreateProfilesAsync([sent]);

        written.Should().ContainSingle().Which.Should().BeSameAs(sent);
        written.Invalidated.Should().ContainSingle();
        _changes.Deleted.Should().ContainSingle().Which.Should().BeSameAs(stored);
    }

    [Fact]
    public async Task ABatchCreateWithOneDocumentWithNoStoreToWrite_AnswersAndAnnouncesOnlyTheOtherOne()
    {
        const string emptyId = "5f8d0c1e8a7b4c3d9e5f0002";
        var served = Fresh();
        var empty = Document(emptyId);
        empty.Store = new Dictionary<string, ProfileData>();
        var events = new Mock<IDataEventSink<Profile>>();
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);
        var writable = Document();

        var written = await service.CreateProfilesAsync([empty, writable]);

        written.Should().ContainSingle().Which.Should().BeSameAs(writable);
        _changes.Created.Should().ContainSingle().Which.Should().BeSameAs(served);
        events.Verify(e => e.OnCreatedAsync(
            It.Is<IReadOnlyList<Profile>>(items => items.Count == 1 && ReferenceEquals(items[0], served)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AReadBackTheStoreFails_DoesNotFailTheCommittedWrite()
    {
        var events = new Mock<IDataEventSink<Profile>>();
        _projection
            .Setup(p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));
        var service = new ProfileWriteService(
            _decomposer.Object, _projection.Object, _therapySettings.Object, _changes, events.Object,
            Mock.Of<IDocumentProcessingService>(), NullLogger<ProfileWriteService>.Instance);

        var written = await service.CreateProfilesAsync([Document()]);

        written.Should().ContainSingle();
        _changes.Batches.Should().BeEmpty();
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APruneWhoseReadFails_StillDeletesEveryChosenDocument()
    {
        string[] ids = ["5f8d0c1e8a7b4c3d9e5f0001", "5f8d0c1e8a7b4c3d9e5f0002", "5f8d0c1e8a7b4c3d9e5f0003"];
        _therapySettings.Setup(t => t.GetDocumentIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ids);
        _projection
            .Setup(p => p.GetStoredProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));
        _decomposer
            .Setup(d => d.DeleteDocumentAsync(It.IsAny<string>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        (await Service().PruneProfilesAsync(keep: 1)).Should().Be(2);

        _decomposer.Verify(d => d.DeleteDocumentAsync(ids[2], WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ADelete_AnnouncesTheDocumentAsStored_NotWithTheRegistrationAReadLaysOverIt()
    {
        var stored = Store();
        _projection
            .Setup(p => p.GetProfileByIdAsync(Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = Id, DeviceToken = "fake-token" });
        _decomposer
            .Setup(d => d.DeleteDocumentAsync(Id, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        (await Service().DeleteProfileAsync(Id)).Should().BeTrue();

        _changes.Deleted.Should().ContainSingle().Which.Should().BeSameAs(stored);
    }

    private static ProfileData StoreOf(int entries) => new()
    {
        Sens = [.. Enumerable.Range(0, entries).Select(i => new TimeValue { TimeAsSeconds = i, Value = 50 })],
    };

    private static Profile WithStores(int stores, int entries)
    {
        var profile = Document();
        profile.Store = Enumerable.Range(0, stores).ToDictionary(i => $"Store {i}", _ => StoreOf(entries));
        return profile;
    }

    [Theory]
    [InlineData(ProfileStoreLimits.MaxStores, ScheduleEntryTime.MaxEntries, false)]
    [InlineData(ProfileStoreLimits.MaxStores + 1, 1, true)]
    [InlineData(1, ScheduleEntryTime.MaxEntries + 1, true)]
    public async Task ADocumentAboveTheStoreLimits_IsRefusedWhole(int stores, int entries, bool refused)
    {
        var create = () => Service().CreateProfilesAsync([WithStores(stores, entries)]);
        var update = () => Service().UpdateProfileAsync(Id, WithStores(stores, entries));

        if (refused)
        {
            await create.Should().ThrowAsync<InputRefusedException>();
            await update.Should().ThrowAsync<InputRefusedException>();
        }
        else
        {
            await create.Should().NotThrowAsync();
            await update.Should().NotThrowAsync();
        }

        _decomposer.Verify(
            d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()),
            refused ? Times.Never() : Times.Exactly(2));
    }

    [Fact]
    public async Task ASync_StoresTheOtherDocumentsOfABatchWithOneAboveTheLimits()
    {
        var large = WithStores(1, ScheduleEntryTime.MaxEntries + 1);
        var honest = Document("5f8d0c1e8a7b4c3d9e5f0002");

        await Service().ReplaceProfilesAsync([large, honest], RemoteControlStamp.DocumentTime);

        _decomposer.Verify(d => d.ReplaceBatchAsync(
            It.Is<IReadOnlyList<Profile>>(sent => sent.Count == 1 && sent[0] == honest),
            It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()));
    }
}
