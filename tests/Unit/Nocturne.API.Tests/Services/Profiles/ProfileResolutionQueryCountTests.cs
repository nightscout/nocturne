using FluentAssertions;
using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// Resolving the ids of a profile create, and reading the documents back, take the same repository calls
/// whatever the number of ids, whichever way each id names its document.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileResolutionQueryCountTests
{
    private const string Stored = "5f1d7a3b9c0e4a2b8d6c1e0a";

    private readonly Mock<ITherapySettingsRepository> _therapyRepo = new();
    private readonly ProfileProjectionService _sut;

    public ProfileResolutionQueryCountTests()
    {
        var row = new TherapySettings
        {
            Id = Guid.CreateVersion7(),
            LegacyId = $"{Stored}:Default",
            ProfileName = "Default",
            Timestamp = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc),
            ModifiedAt = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc),
        };
        _therapyRepo.ServeDocuments([row]);
        _therapyRepo.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetNamedRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<TherapySettings>>());
        _therapyRepo.Setup(r => r.GetByGuidRangesAsync(It.IsAny<IReadOnlyCollection<(string Id, Guid Low, Guid High)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, TherapySettings>());
        _therapyRepo.Setup(r => r.GetServedDeletedDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        _therapyRepo.Setup(r => r.GetDocumentIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _therapyRepo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        _sut = new ProfileProjectionService(
            _therapyRepo.Object,
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            Mock.Of<IRemoteControlRegistrationRepository>(),
            Mock.Of<ITenantAccessor>());
    }

    private static List<string> Ids(int perKind) =>
    [
        Stored,
        .. Enumerable.Range(0, perKind).Select(i => $"5f1d7a3b9c0e4a2b8d6c{i:x4}"),
        .. Enumerable.Range(0, perKind).Select(_ => Guid.CreateVersion7().ToString()),
        .. Enumerable.Range(0, perKind).Select(i => $"profile-{i}"),
    ];

    private int Calls() => _therapyRepo.Invocations.Count;

    [Fact]
    public async Task ResolvingTheIdsOfACreate_TakesTheSameCallsWhateverTheirNumber()
    {
        await _sut.ResolveDocumentIdsAsync(Ids(2));
        var few = Calls();
        _therapyRepo.Invocations.Clear();

        var resolved = await _sut.ResolveDocumentIdsAsync(Ids(40));

        Calls().Should().Be(few);
        resolved.Should().ContainKey(Stored);
    }

    [Fact]
    public async Task ReadingBackTheDocumentsOfACreate_TakesTheSameCallsWhateverTheirNumber()
    {
        await _sut.GetProfilesByIdAsync(Ids(2));
        var few = Calls();
        _therapyRepo.Invocations.Clear();

        var read = await _sut.GetProfilesByIdAsync(Ids(40));

        Calls().Should().Be(few);
        read.Should().ContainKey(Stored);
    }

    [Fact]
    public async Task IdsWithoutAColon_ReadNoNamedRows()
    {
        await _sut.ResolveDocumentIdsAsync(Ids(3));

        _therapyRepo.Verify(
            r => r.GetNamedRowsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnlyTheIdsWithAColon_ReadNamedRows()
    {
        await _sut.ResolveDocumentIdsAsync([.. Ids(3), "a:b"]);

        _therapyRepo.Verify(
            r => r.GetNamedRowsAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 1 && ids.Contains("a:b")),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
