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
    /// activity, as its rows said when the pull pointed it at the stored activity: any row that holds an accepted
    /// send says so.
    /// </summary>
    [Theory]
    [InlineData(true, new[] { true })]
    [InlineData(false, new[] { false })]
    [InlineData(true, new[] { false, true })]
    public async Task AnAppliedUpstreamEdit_KeepsWhetherUpstreamAcceptedASendOfTheActivity(bool accepted, bool[] rowsAccepted)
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

        using (NightscoutPull.Begin())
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

    private static Activity Activity(double minutes) => new()
    {
        Id = LegacyId,
        Type = "exercise",
        CreatedAt = "2026-03-01T09:00:00.000Z",
        Duration = minutes,
        DataSource = DataSources.NightscoutConnector,
    };
}
