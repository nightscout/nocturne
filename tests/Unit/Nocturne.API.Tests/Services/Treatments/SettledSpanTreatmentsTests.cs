using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A client of the legacy treatments is told of an override or target that another one ended, since the
/// write that ended it was not given it.
/// </summary>
[Trait("Category", "Unit")]
public class SettledSpanTreatmentsTests
{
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
    public async Task Only_a_span_that_was_ended_and_is_served_as_a_treatment_is_read()
    {
        var ended = Span();

        await PublishAsync(
            updated: [ended, Span(originalId: "edited"), Span(StateSpanCategory.PumpMode), Span(originalId: null)],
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
}
