using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

[Trait("Category", "Unit")]
public sealed class SettledSpanTreatmentsTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid SpanId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    private readonly RecentWrites _recent = new(TimeProvider.System);

    /// <summary>Another write moves the end again after the first read of it, and may have sent its event already.</summary>
    [Theory]
    [InlineData(true, new[] { 60.0, 30.0 })]
    [InlineData(false, new[] { 60.0 })]
    public async Task The_last_end_a_client_is_sent_is_the_one_stored(bool overlapped, double[] sent)
    {
        var overlapping = Writes();
        var other = Writes();
        var stored = 60.0;
        var projection = new Mock<IV4ToLegacyProjectionService>();
        projection.Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                ids.ToDictionary(id => id, id => new Treatment { Id = id, Duration = stored }));
        var ends = new List<double?>();
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) =>
            {
                if (overlapped && ends.Count == 0)
                {
                    stored = 30;
                    other.Note([SpanId]);
                }

                ends.Add(((Treatment)((StorageDocumentEvent)payload).Doc).Duration);
            })
            .Returns(Task.CompletedTask);
        var span = new StateSpan
        {
            RecordId = SpanId, Category = StateSpanCategory.Override, OriginalId = "running", Source = "uploader",
            Metadata = new Dictionary<string, object> { ["utcOffset"] = 0 },
        };
        LegacyTreatmentTables.ServesStateSpan(span).Should().BeTrue();

        await new SettledSpanTreatments(
                new ServiceCollection().AddSingleton(projection.Object).BuildServiceProvider(),
                new SignalRTreatmentEventSink(broadcast.Object), NullLogger<SettledSpanTreatments>.Instance, overlapping)
            .OnChangedAsync(
                new RecordsChanged([
                    new RecordTypeChange(typeof(StateSpan), WriteOrigin.Live, [], [span], []) { Settled = new HashSet<Guid> { SpanId } },
                ]),
                CancellationToken.None);

        ends.Should().Equal(sent.Select(end => (double?)end));
    }

    private OverlappingWrites Writes() =>
        new(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);
}
