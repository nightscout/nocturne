using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Profiles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// A profile the Nightscout connector pulled is announced inside the pull, so the write-back sink does not
/// post it back to its own Nightscout.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileWriteServiceWriteBackEchoTests
{
    private readonly FakeHttpHandler _upstream = new(_ => new HttpResponseMessage(HttpStatusCode.OK));

    private ProfileWriteService Service()
    {
        var storedIds = new HashSet<string>(StringComparer.Ordinal);
        var decomposer = new Mock<IProfileDecomposer>();
        decomposer
            .Setup(d => d.ReplaceBatchAsync(It.IsAny<IReadOnlyList<Profile>>(), It.IsAny<WriteOrigin>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Profile> batch, WriteOrigin _, RemoteControlStamp _, CancellationToken _) =>
                storedIds.UnionWith(batch.Select(p => p.Id!)))
            .ReturnsAsync(new InvalidatingDecomposition<Profile>());
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader
            .Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NightscoutConnectorConfiguration
            {
                Url = "https://nightscout.example.com",
                ApiSecret = "test-secret-12345",
                WriteBackEnabled = true,
                WriteBackBatchSize = 50,
            });
        var sink = new NightscoutProfileWriteBackSink(
            new HttpClient(_upstream),
            loader.Object,
            new NightscoutCircuitBreaker(new FakeTimeProvider()),
            Mock.Of<ITenantAccessor>(),
            Mock.Of<IWriteBackSentIds<Profile>>(),
            NullLogger<NightscoutProfileWriteBackSink>.Instance);

        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => (IReadOnlyDictionary<string, Profile>)ids
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(id => id, id => new Profile { Id = id }, StringComparer.Ordinal));
        projection
            .Setup(p => p.GetStoredProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => (IReadOnlyDictionary<string, Profile>)ids
                .Where(storedIds.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(id => id, id => new Profile { Id = id }, StringComparer.Ordinal));
        projection
            .Setup(p => p.ResolveDocumentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());

        return new ProfileWriteService(
            decomposer.Object,
            projection.Object,
            Mock.Of<ITherapySettingsRepository>(),
            new RecordingDocumentChanges<Profile>(),
            sink,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileWriteService>.Instance);
    }

    private static Profile Document(string name, string? dataSource)
    {
        var profile = new Profile
        {
            Id = Guid.CreateVersion7().ToString(),
            DefaultProfile = name,
            Store = new Dictionary<string, ProfileData> { [name] = new() },
        };
        profile.PublishedBy(dataSource);
        return profile;
    }

    [Fact]
    public async Task AProfileTheNightscoutConnectorPulled_IsNotPostedBackToNightscout()
    {
        var service = Service();
        var pulled = Document("Pulled", DataSources.NightscoutConnector);

        using (NightscoutPull.Begin())
        {
            await service.CreateProfilesAsync([pulled]);
            await service.CreateProfilesAsync([pulled]);
        }

        _upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AProfileCreatedInNocturne_IsPostedToNightscout()
    {
        await Service().CreateProfilesAsync([Document("Mine", dataSource: null)]);

        _upstream.CallsTo("/api/v1/profile").Should().Be(1);
    }
}
