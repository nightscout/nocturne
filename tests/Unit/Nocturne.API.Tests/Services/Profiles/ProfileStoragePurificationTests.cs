using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Tests.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// <see cref="ProfileWriteService"/> purifies the profiles it creates or replaces, so a connector's publisher stores
/// free text as 15.0.9's storage purifier does: markup is stripped, and text that is not markup is kept. The other
/// record kinds are tested beside their services (<c>EntryStoragePurificationTests</c>,
/// <c>TreatmentStoragePurificationTests</c>, <c>DeviceStatusStoragePurificationTests</c>).
/// </summary>
[Trait("Category", "Unit")]
public class ProfileStoragePurificationTests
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

    private static (ProfileWriteService Service, List<Profile> Written) Profiles()
    {
        var written = new List<Profile>();
        var decomposer = new Mock<IProfileDecomposer>();
        decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Profile> batch, WriteOrigin _, RemoteControlStamp _, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync(new InvalidatingDecomposition<Profile>());
        decomposer
            .Setup(d => d.ReplaceBatchAsync(
                It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Profile> batch, WriteOrigin _, RemoteControlStamp _, CancellationToken _) => written.AddRange(batch))
            .ReturnsAsync(new InvalidatingDecomposition<Profile>());
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Profile>());
        var service = new ProfileWriteService(
            decomposer.Object, projection.Object, Mock.Of<ITherapySettingsRepository>(), Mock.Of<IProfileMoveStamper>(),
            Mock.Of<IRecordChangePublisher>(), Mock.Of<IDataEventSink<Profile>>(), Processing,
            NullLogger<ProfileWriteService>.Instance);
        return (service, written);
    }

    /// <summary>The real writer over a decomposer that records what it is given, for a controller test to drive.</summary>
    public static (IProfileWriteService Service, List<Profile> Written) Real() => Profiles();

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_created_profile_is_stored_purified(string sent, string stored)
    {
        var (service, written) = Profiles();

        await service.CreateProfilesAsync([new Profile { DefaultProfile = sent }]);

        written.Should().ContainSingle().Which.DefaultProfile.Should().Be(stored);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_connector_profile_replace_is_stored_purified(string sent, string stored)
    {
        var (service, written) = Profiles();

        (await PurifyingMetadataPublisher.Create(profiles: service).PublishProfilesAsync(
            [new Profile { DefaultProfile = sent }], "test-source", WriteOrigin.Live)).Should().BeTrue();

        written.Should().ContainSingle().Which.DefaultProfile.Should().Be(stored);
    }
}
