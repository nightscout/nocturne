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
    [InlineData("nothing", new[] { "update 60" })]
    [InlineData("end", new[] { "update 60", "update 30" })]
    [InlineData("delete", new[] { "update 60", "delete" })]
    public async Task The_last_event_a_client_is_sent_is_what_is_stored(string meanwhile, string[] sent)
    {
        var overlapping = Writes();
        var other = Writes();
        var stored = 60.0;
        var projection = new Mock<IV4ToLegacyProjectionService>();
        projection.Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                ids.ToDictionary(id => id, id => new Treatment { Id = id, RecordId = Guid.Parse(id), Duration = stored }));
        projection.Setup(p => p.GetServedRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> _, CancellationToken _) => new ServedByRows(
                meanwhile == "delete" ? [] : [new Treatment { Id = SpanId.ToString(), RecordId = SpanId, Duration = stored }],
                [], meanwhile == "delete" ? new HashSet<string> { SpanId.ToString() } : new HashSet<string>(),
                new Dictionary<Guid, IReadOnlySet<string>>(), new HashSet<Guid>(), Array.Empty<Guid>().ToLookup(id => id)));
        var events = new List<string>();
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) =>
            {
                if (meanwhile != "nothing" && events.Count == 0)
                {
                    stored = 30;
                    other.Note([SpanId]);
                }

                events.Add($"update {((Treatment)((StorageDocumentEvent)payload).Doc).Duration}");
            })
            .Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageDeleteAsync("treatments", It.IsAny<object>()))
            .Callback(() => events.Add("delete")).Returns(Task.CompletedTask);
        var span = new StateSpan
        {
            RecordId = SpanId,
            Category = StateSpanCategory.Override,
            OriginalId = "running",
            Source = "uploader",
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

        events.Should().Equal(sent);
    }

    private OverlappingWrites Writes() =>
        new(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);
}
