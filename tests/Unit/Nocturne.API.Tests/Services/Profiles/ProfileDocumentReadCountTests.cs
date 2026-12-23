using FluentAssertions;
using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// A profile read by id reads the document's rows once: the read that resolves the id is the one that
/// assembles the document, and a batch reads only the documents its resolution did not.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileDocumentReadCountTests
{
    private const string DocumentA = "5f1d7a3b9c0e4a2b8d6c1e0a";
    private const string DocumentB = "5f1d7a3b9c0e4a2b8d6c1e0b";

    private readonly Mock<ITherapySettingsRepository> _therapyRepo = new();
    private readonly Dictionary<string, TherapySettings> _byLegacyId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TherapySettings[]> _named = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TherapySettings[]> _documents = new(StringComparer.Ordinal);
    private readonly ProfileProjectionService _sut;

    public ProfileDocumentReadCountTests()
    {
        _therapyRepo.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) =>
                ids.Where(_byLegacyId.ContainsKey).Select(id => _byLegacyId[id]).ToList());
        _therapyRepo.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetNamedRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                (IReadOnlyDictionary<string, IReadOnlyList<TherapySettings>>)ids
                    .Where(_named.ContainsKey)
                    .ToDictionary(id => id, id => (IReadOnlyList<TherapySettings>)_named[id], StringComparer.Ordinal));
        _therapyRepo.Setup(r => r.GetDocumentRowsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => _documents.GetValueOrDefault(id) ?? []);
        _therapyRepo.Setup(r => r.GetDocumentRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                (IReadOnlyDictionary<string, IReadOnlyList<TherapySettings>>)ids
                    .Where(_documents.ContainsKey)
                    .ToDictionary(id => id, id => (IReadOnlyList<TherapySettings>)_documents[id], StringComparer.Ordinal));
        _therapyRepo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetDocumentIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetByGuidRangesAsync(It.IsAny<IReadOnlyCollection<(string Id, Guid Low, Guid High)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, TherapySettings>());

        _sut = new ProfileProjectionService(
            _therapyRepo.Object,
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            Mock.Of<IRemoteControlRegistrationRepository>(),
            Mock.Of<ITenantAccessor>());
    }

    private TherapySettings Stored(string documentId, string? name = "Default")
    {
        var row = new TherapySettings
        {
            Id = Guid.CreateVersion7(),
            LegacyId = $"{documentId}:{name}",
            ProfileName = name!,
            Timestamp = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc),
            ModifiedAt = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc),
        };
        _documents[documentId] = [row];
        return row;
    }

    private int SingleReads(string id) =>
        _therapyRepo.Invocations.Count(i =>
            i.Method.Name == nameof(ITherapySettingsRepository.GetDocumentRowsAsync)
            && i.Arguments[0] is string read && read == id);

    private int RowReads(string id) =>
        SingleReads(id) + _therapyRepo.Invocations.Count(i =>
            i.Method.Name == nameof(ITherapySettingsRepository.GetDocumentRowsAsync)
            && i.Arguments[0] is IReadOnlyCollection<string> read && read.Contains(id));

    [Fact]
    public async Task AReadByDocumentId_ReadsTheDocumentsRowsOnce()
    {
        Stored(DocumentA);

        var profile = await _sut.GetProfileByIdAsync(DocumentA);

        profile!.Id.Should().Be(DocumentA);
        RowReads(DocumentA).Should().Be(1);
    }

    [Fact]
    public async Task AReadByAnIdTheDocumentIsFoundUnderAnotherWay_ReadsTheDocumentsRowsOnce()
    {
        var row = Stored(DocumentA);
        _byLegacyId[row.LegacyId!] = row;

        var profile = await _sut.GetProfileByIdAsync(row.LegacyId!);

        profile!.Id.Should().Be(DocumentA);
        SingleReads(DocumentA).Should().Be(1, "the legacy id names a row, so the document's rows are read by its id");
        SingleReads(row.LegacyId!).Should().Be(0);
    }

    [Fact]
    public async Task AReadByAnIdThatIsAPrefixOfAnotherDocumentsKey_ReadsTheDocumentByItsOwnId()
    {
        var row = Stored("a");
        row.LegacyId = "a:b:c";
        row.ProfileName = "b:c";
        _named["a:b"] = [row];

        var profile = await _sut.GetProfileByIdAsync("a:b");

        profile!.Id.Should().Be("a");
        RowReads("a").Should().Be(1, "the rows read by the prefix are not known to be the document's own");
    }

    [Fact]
    public async Task ABatchOfDocumentIds_ReadsNoDocumentTwice()
    {
        Stored(DocumentA);
        Stored(DocumentB);

        var profiles = await _sut.GetProfilesByIdAsync([DocumentA, DocumentB]);

        profiles.Keys.Should().BeEquivalentTo(DocumentA, DocumentB);
        RowReads(DocumentA).Should().Be(1);
        RowReads(DocumentB).Should().Be(1);
    }

    [Fact]
    public async Task ABatchReadsInTheBatchOnlyTheDocumentsItsResolutionDidNotRead()
    {
        Stored(DocumentA);
        var viaLegacyId = Stored(DocumentB);
        _byLegacyId[viaLegacyId.LegacyId!] = viaLegacyId;

        var profiles = await _sut.GetProfilesByIdAsync([DocumentA, viaLegacyId.LegacyId!]);

        profiles.Keys.Should().BeEquivalentTo(DocumentA, viaLegacyId.LegacyId!);
        profiles[DocumentA].Id.Should().Be(DocumentA);
        profiles[viaLegacyId.LegacyId!].Id.Should().Be(DocumentB);
        RowReads(DocumentA).Should().Be(1);
        _therapyRepo.Verify(r => r.GetDocumentRowsAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 1 && ids.Contains(DocumentB)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ABatchNamingOneDocumentTwice_ServesItUnderBothIds()
    {
        var row = Stored(DocumentA);
        _byLegacyId[row.LegacyId!] = row;

        var profiles = await _sut.GetProfilesByIdAsync([DocumentA, row.LegacyId!]);

        profiles.Keys.Should().BeEquivalentTo(DocumentA, row.LegacyId!);
        profiles.Values.Should().OnlyContain(p => p.Id == DocumentA);
    }

    [Fact]
    public async Task ABatchOfUnknownIds_ReadsNothingMore()
    {
        (await _sut.GetProfilesByIdAsync([DocumentA])).Should().BeEmpty();

        RowReads(DocumentA).Should().Be(1, "the one read that settles whether the id is a document's own");
    }

    [Fact]
    public async Task AStoredBatchOfDocumentIds_ReadsTheRowsInOneCall_AndLaysNoRegistrationOverTheNewest()
    {
        Stored(DocumentA);
        Stored(DocumentB);
        var registrations = new Mock<IRemoteControlRegistrationRepository>();
        var sut = new ProfileProjectionService(
            _therapyRepo.Object,
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            registrations.Object,
            Mock.Of<ITenantAccessor>());

        var profiles = await sut.GetStoredProfilesByIdAsync([DocumentA, DocumentB, "unknown"]);

        profiles.Keys.Should().BeEquivalentTo(DocumentA, DocumentB);
        _therapyRepo.Verify(r => r.GetDocumentRowsAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(DocumentA) && ids.Contains(DocumentB)), It.IsAny<CancellationToken>()), Times.Once);
        _therapyRepo.Verify(r => r.GetDocumentRowsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        registrations.Verify(r => r.GetLastChangedAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ABatchReadForAClient_LaysTheRemoteControlRegistrationOverTheNewestDocument_AsAStoredOneDoesNot()
    {
        Stored(DocumentA);
        var registrations = new Mock<IRemoteControlRegistrationRepository>();
        var sut = new ProfileProjectionService(
            _therapyRepo.Object,
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            registrations.Object,
            Mock.Of<ITenantAccessor>());

        await sut.GetProfilesByIdAsync([DocumentA]);

        registrations.Verify(r => r.GetLastChangedAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
