using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A client of the legacy treatments is told of an override or target that another one ended, since the
/// write that ended it was not given it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SettledSpanTreatmentsTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid SpanId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly Mock<IV4ToLegacyProjectionService> _projection = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<Treatment> _updated = [];
    private readonly List<string> _read = [];
    private readonly Dictionary<string, Treatment> _served = [];

    public SettledSpanTreatmentsTests()
    {
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>, CancellationToken>((ids, _) => _read.AddRange(ids))
            .ReturnsAsync(() => _served);
        _broadcast.Setup(b => b.BroadcastStorageUpdateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) => _updated.Add((Treatment)((StorageDocumentEvent)payload).Doc))
            .Returns(Task.CompletedTask);
    }

    private static StateSpan Span(StateSpanCategory category = StateSpanCategory.Override, string? originalId = "upload-1") => new()
    {
        Id = originalId,
        RecordId = Guid.CreateVersion7(),
        OriginalId = originalId,
        Category = category,
        State = "Custom",
        Source = "aaps",
        StartTimestamp = new DateTime(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc),
    };

    private Task PublishAsync(IReadOnlyList<StateSpan> updated, IReadOnlyList<StateSpan> settled, WriteOrigin origin = WriteOrigin.Live)
    {
        var services = new ServiceCollection().AddSingleton(_projection.Object).BuildServiceProvider();
        return new SettledSpanTreatments(
            services, new SignalRTreatmentEventSink(_broadcast.Object), NullLogger<SettledSpanTreatments>.Instance).OnChangedAsync(
            new RecordsChanged(
                [new RecordTypeChange(typeof(StateSpan), origin, [], updated, []) { Settled = [.. settled.Select(s => s.RecordId!.Value)] }]),
            CancellationToken.None);
    }

    [Theory]
    [InlineData(null, "aaps")]
    [InlineData("loop", "loop")]
    public async Task The_treatment_of_a_span_another_one_ended_is_sent_as_an_update_that_names_its_source(string? served, string sent)
    {
        var ended = Span();
        _served[ended.RecordId.ToString()!] = new Treatment { Id = "t1", DataSource = served };

        await PublishAsync(updated: [ended, ended], settled: [ended]);

        _read.Should().Equal(ended.RecordId.ToString());
        _updated.Should().ContainSingle().Which.Should().Match<Treatment>(t => t.Id == "t1" && t.DataSource == sent);
    }

    [Fact]
    public async Task Two_spans_served_as_one_treatment_send_it_once()
    {
        var (first, second) = (Span(), Span(originalId: "upload-2"));
        _served[first.RecordId.ToString()!] = new Treatment { Id = "t1" };
        _served[second.RecordId.ToString()!] = new Treatment { Id = "t1" };

        await PublishAsync(updated: [first, second], settled: [first, second]);

        _updated.Should().ContainSingle();
    }

    [Fact]
    public async Task Only_a_span_that_a_live_write_ended_is_read()
    {
        var ended = Span();

        await PublishAsync(
            updated: [ended, Span(originalId: "edited")],
            settled: [ended]);
        await PublishAsync(updated: [ended], settled: [ended], WriteOrigin.Backfill);

        _read.Should().Equal(ended.RecordId.ToString());
    }

    [Theory]
    [InlineData(StateSpanCategory.PumpMode, "upload-1")]
    [InlineData(StateSpanCategory.Override, null)]
    public async Task A_span_that_is_no_treatment_of_its_own_reads_and_sends_nothing(StateSpanCategory category, string? originalId)
    {
        var ended = Span(category, originalId);

        await PublishAsync(updated: [ended], settled: [ended]);

        _read.Should().BeEmpty();
        _broadcast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_read_that_fails_does_not_fail_the_write_that_committed()
    {
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("lost"));
        var ended = Span();

        var publish = () => PublishAsync(updated: [ended], settled: [ended]);

        await publish.Should().NotThrowAsync();
        _broadcast.VerifyNoOtherCalls();
    }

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
