using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class ActivityDecomposerAppliedEditTests
{
    private const string LegacyId = "act-1";

    /// <summary>
    /// An upstream edit of an activity write-back sent is kept with whether upstream had accepted a send of the
    /// activity, as its rows said when the pull or the import pointed it at the stored activity: any row that holds an accepted
    /// send says so.
    /// </summary>
    [Theory]
    [InlineData(true, new[] { true }, false)]
    [InlineData(false, new[] { false }, false)]
    [InlineData(true, new[] { false, true }, false)]
    [InlineData(true, new[] { true }, true)]
    public async Task AnAppliedUpstreamEdit_KeepsWhetherUpstreamAcceptedASendOfTheActivity(bool accepted, bool[] rowsAccepted, bool import)
    {
        var now = DateTimeOffset.UtcNow;
        string[] sent = [WriteBackFingerprint.Of(Activity(30))];
        var keys = new Mock<IDecomposedActivityKeys>();
        keys.Setup(k => k.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { LegacyId }, new HashSet<string>()));
        keys.Setup(k => k.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), DataSources.NightscoutConnector, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. rowsAccepted.Select(row => new WriteBackSendable(
                LegacyId, "xdrip", row ? WriteBackFingerprint.Accepted(null, sent, now) : WriteBackFingerprint.Sending(null, sent, now, "replaced-upstream")))]);
        var decomposer = ActivityDecomposerDoubles.Build(keys: keys.Object);
        var edited = Activity(60);

        using (import ? NightscoutImport.Begin() : NightscoutPull.Begin())
        {
            (await decomposer.PointAtStoredAsync([edited])).Should().ContainSingle()
                .Which.Value.Should().Be(PulledCopy.UpstreamEdit);
            await decomposer.RecordAppliedAsync([edited]);
        }

        keys.Verify(
            k => k.RecordAppliedAsync(
                It.Is<IReadOnlyList<WriteBackSentRecord>>(records => records.Single().LegacyId == LegacyId
                    && records.Single().Documents.SequenceEqual(new[] { WriteBackFingerprint.Of(edited) })
                    && records.Single().RecordAccepted == accepted),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>An imported activity write-back sent unchanged is its echo, and one Nocturne never sent is not.</summary>
    [Theory]
    [InlineData(true, PulledCopy.Echo)]
    [InlineData(false, PulledCopy.Unsent)]
    public async Task AnImportedCopy_IsTheEchoOfASentActivityAlone(bool sent, PulledCopy copy)
    {
        WriteBackSendable[] sendable = sent
            ? [new WriteBackSendable(LegacyId, "xdrip", WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(Activity(30))], DateTimeOffset.UtcNow))]
            : [];
        var keys = new Mock<IDecomposedActivityKeys>();
        keys.Setup(k => k.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { LegacyId }, new HashSet<string>()));
        keys.Setup(k => k.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sendable);
        var imported = Activity(30);

        using (NightscoutImport.Begin())
        {
            (await ActivityDecomposerDoubles.Build(keys: keys.Object).PointAtStoredAsync([imported])).GetValueOrDefault(imported)
                .Should().Be(copy);
        }
    }

    /// <summary>An import removes the credentials of a page before it compares it with what write-back sent.</summary>
    [Fact]
    public async Task AnImportedCopyWithCredentials_IsStillTheEchoOfASentActivity()
    {
        static Activity WithCredentials()
        {
            var activity = Activity(30);
            activity.AdditionalProperties = new() { ["secret"] = "s", ["token"] = "t", ["kept"] = 1 };
            return activity;
        }

        var keys = new Mock<IDecomposedActivityKeys>();
        keys.Setup(k => k.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { LegacyId }, new HashSet<string>()));
        keys.Setup(k => k.GetLegacyIdsWriteBackMaySendAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WriteBackSendable(LegacyId, "xdrip", WriteBackFingerprint.Accepted(null, [WriteBackFingerprint.Of(WithCredentials())], DateTimeOffset.UtcNow))]);
        var imported = WithCredentials();
        new Nocturne.API.Services.Legacy.DocumentProcessingService(
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<Nocturne.API.Services.Legacy.DocumentProcessingService>.Instance)
            .PurifyDocument(imported);

        using (NightscoutImport.Begin())
            (await ActivityDecomposerDoubles.Build(keys: keys.Object).PointAtStoredAsync([imported])).GetValueOrDefault(imported)
                .Should().Be(PulledCopy.Echo);

        imported.AdditionalProperties.Should().ContainSingle().Which.Key.Should().Be("kept");
    }

    private static Activity Activity(double minutes) => new()
    {
        Id = LegacyId,
        Type = "exercise",
        CreatedAt = "2026-03-01T09:00:00.000Z",
        Duration = minutes,
        DataSource = DataSources.NightscoutConnector,
    };
}
