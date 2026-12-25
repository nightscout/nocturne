using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Multitenancy;
using System.Globalization;
using System.Net;
using System.Text;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

/// <summary>
/// The remote still holds open an exercise this instance stored ended under the mirror's key, as after the
/// migration merges a Tandem exercise's finished copy into the row the mirror stored open.
/// </summary>
public class NocturneRemoteStateSpanMirrorTests
{
    private const string Id = "tandem_usermode_1300";
    private const string Mirrored = "nocturneremote_" + Id;
    private static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 6, 10, 11, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LaterEnd = new(2026, 6, 10, 11, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task An_open_copy_of_a_stored_ended_span_with_the_same_start_leaves_it_ended()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, End));

        var result = await fixture.SyncAsync(Remote(Start, end: null));

        result.Errors.Should().BeEmpty();
        var stored = fixture.StoredSpans().Should().ContainSingle().Subject;
        stored.OriginalId.Should().Be(Mirrored);
        stored.StartTimestamp.Should().Be(Start);
        stored.EndTimestamp.Should().Be(End);
    }

    [Fact]
    public async Task An_open_copy_of_a_stored_ended_span_a_person_moved_to_another_category_leaves_it_ended()
    {
        var moved = Stored(Start, End);
        moved.Category = StateSpanCategory.Illness;
        var fixture = await Fixture.StoringAsync(moved);

        await fixture.SyncAsync(Remote(Start, end: null));

        var stored = fixture.StoredSpans().Should().ContainSingle().Subject;
        (stored.Category, stored.EndTimestamp).Should().Be((StateSpanCategory.Illness, End));
    }

    [Fact]
    public async Task An_open_copy_whose_start_differs_below_the_millisecond_leaves_the_stored_span_ended()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, End));

        await fixture.SyncAsync(Remote(Start.AddTicks(4321), end: null));

        fixture.StoredSpans().Should().ContainSingle().Which.EndTimestamp.Should().Be(End);
    }

    [Fact]
    public async Task An_open_copy_whose_uuid_id_differs_in_case_leaves_the_stored_span_ended()
    {
        var uuid = Guid.CreateVersion7().ToString();
        var fixture = await Fixture.StoringAsync(Stored(Start, End, "nocturneremote_" + uuid));

        await fixture.SyncAsync(Remote(Start, end: null, id: uuid.ToUpperInvariant()));

        fixture.StoredSpans().Should().ContainSingle().Which.EndTimestamp.Should().Be(End);
    }

    [Fact]
    public async Task A_span_keyed_as_a_local_connectors_row_is_stored_under_the_mirrors_key()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, End, Id), "tconnectsync-connector");

        await fixture.SyncAsync(Remote(Start, LaterEnd));

        fixture.StoredSpans().Select(span => (span.OriginalId, span.EndTimestamp))
            .Should().BeEquivalentTo([(Id, (DateTime?)End), (Mirrored, (DateTime?)LaterEnd)]);
    }

    [Fact]
    public async Task An_open_span_with_another_start_than_the_stored_ended_one_is_published()
    {
        var otherStart = Start.AddMinutes(5);
        var fixture = await Fixture.StoringAsync(Stored(Start, End));

        await fixture.SyncAsync(Remote(otherStart, end: null));

        var stored = fixture.StoredSpans().Should().ContainSingle().Subject;
        stored.StartTimestamp.Should().Be(otherStart);
        stored.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task An_ended_span_over_a_stored_ended_one_with_the_same_start_is_published()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, End));

        await fixture.SyncAsync(Remote(Start, LaterEnd));

        var stored = fixture.StoredSpans().Should().ContainSingle().Subject;
        stored.StartTimestamp.Should().Be(Start);
        stored.EndTimestamp.Should().Be(LaterEnd);
    }

    [Fact]
    public async Task An_open_span_over_a_stored_open_one_with_the_same_start_is_published()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, end: null));

        await fixture.SyncAsync(Remote(Start, end: null, state: "Exercise (Timed)"));

        var stored = fixture.StoredSpans().Should().ContainSingle().Subject;
        stored.State.Should().Be("Exercise (Timed)");
        stored.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task An_exclusion_the_remote_ended_before_the_resume_point_gets_its_end()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, end: null, category: StateSpanCategory.DataExclusion));

        var result = await fixture.ResumeAsync(new RemoteFake(ended: RemoteExclusion(End)));

        result.Errors.Should().BeEmpty();
        fixture.StoredSpans().Should().ContainSingle().Which.EndTimestamp.Should().Be(End);
    }

    [Fact]
    public async Task An_exclusion_refused_while_it_was_open_arrives_after_the_remote_ends_it()
    {
        var fixture = new Fixture();

        await fixture.ResumeAsync(new RemoteFake(ended: RemoteExclusion(End)));

        fixture.StoredSpans().Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            OriginalId = Mirrored,
            Category = StateSpanCategory.DataExclusion,
            StartTimestamp = Start,
            EndTimestamp = (DateTime?)End,
        });
    }

    [Fact]
    public async Task An_exclusion_a_person_ended_here_keeps_that_end()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, End, category: StateSpanCategory.DataExclusion));

        await fixture.ResumeAsync(new RemoteFake(ended: RemoteExclusion(LaterEnd)));

        fixture.StoredSpans().Should().ContainSingle().Which.EndTimestamp.Should().Be(End);
    }

    [Fact]
    public async Task An_exclusion_a_person_moved_to_another_category_here_stays_there()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, end: null));

        await fixture.ResumeAsync(new RemoteFake(ended: RemoteExclusion(End)));

        var stored = fixture.StoredSpans().Should().ContainSingle().Subject;
        stored.Category.Should().Be(StateSpanCategory.Exercise);
        stored.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task An_exclusion_a_person_deleted_here_does_not_come_back()
    {
        var fixture = new Fixture();
        fixture.DeletedKeys.Add(Mirrored);

        await fixture.ResumeAsync(new RemoteFake(ended: RemoteExclusion(End)));

        fixture.StoredSpans().Should().BeEmpty();
    }

    [Fact]
    public async Task An_exclusion_the_remote_does_not_list_as_ended_stays_open()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, end: null, category: StateSpanCategory.DataExclusion));

        var result = await fixture.ResumeAsync(new RemoteFake());

        result.Errors.Should().BeEmpty();
        fixture.StoredSpans().Should().ContainSingle().Which.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task A_remote_that_does_not_answer_for_its_ended_exclusions_ends_none_and_is_reported()
    {
        var fixture = await Fixture.StoringAsync(Stored(Start, end: null, category: StateSpanCategory.DataExclusion));

        var result = await fixture.ResumeAsync(
            new RemoteFake(ended: RemoteExclusion(End), endedStatus: HttpStatusCode.InternalServerError));

        result.Errors.Should().NotBeEmpty();
        fixture.StoredSpans().Should().ContainSingle().Which.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task A_resumed_sync_reads_the_ended_exclusions_in_one_request()
    {
        var remote = new RemoteFake(ended: RemoteExclusion(End));

        await new Fixture().ResumeAsync(remote);

        remote.EndedReads.Should().ContainSingle().Which.Should()
            .StartWith("?category=DataExclusion&active=false&limit=50&offset=0");
    }

    [Fact]
    public async Task A_full_crawl_and_a_token_without_glucose_do_not_read_the_ended_exclusions()
    {
        var full = new RemoteFake(ended: RemoteExclusion(End));
        var refused = new RemoteFake(ended: RemoteExclusion(End), glucoseStatus: HttpStatusCode.Forbidden);

        await new Fixture().SyncAsync(full);
        await new Fixture().ResumeAsync(refused);

        full.Crawls.Should().BePositive();
        full.EndedReads.Should().BeEmpty();
        refused.Crawls.Should().BePositive();
        refused.EndedReads.Should().BeEmpty();
    }

    private static string RemoteExclusion(DateTime end) =>
        Remote(Start, end, nameof(DataExclusionState.SensorError), category: nameof(StateSpanCategory.DataExclusion));

    private static StateSpan Stored(
        DateTime start, DateTime? end, string id = Mirrored,
        StateSpanCategory category = StateSpanCategory.Exercise) => new()
        {
            OriginalId = id,
            Category = category,
            State = "Exercise",
            StartTimestamp = start,
            EndTimestamp = end,
        };

    private static string Remote(DateTime start, DateTime? end, string state = "Exercise", string id = Id, string category = "Exercise") =>
        $$"""{"id":"{{Guid.CreateVersion7()}}","originalId":"{{id}}","category":"{{category}}","state":"{{state}}","startTimestamp":"{{Iso(start)}}"{{(end is { } e ? $",\"endTimestamp\":\"{Iso(e)}\"" : "")}}}""";

    private static string Iso(DateTime at) => at.ToString("o", CultureInfo.InvariantCulture);

    private sealed class Fixture
    {
        private readonly StoringConnectorPublisher _publisher = new();

        private readonly NocturneRemoteConnectorConfiguration _config = new()
        {
            Url = RemoteFake.BaseUrl,
            AccessToken = "direct-grant-token",
            MaxCount = 50,
            MaxRetryAttempts = 1,
        };

        internal static async Task<Fixture> StoringAsync(StateSpan span, string source = "nocturne-remote-connector")
        {
            var fixture = new Fixture();
            await fixture._publisher.PublishStateSpansAsync([span], source, WriteOrigin.Live);
            return fixture;
        }

        internal IEnumerable<StateSpan> StoredSpans() =>
            _publisher.Stored.Where(held => held.Key.Type == nameof(StateSpan)).Select(held => (StateSpan)held.Value);

        internal HashSet<string> DeletedKeys => _publisher.DeletedStateSpanKeys;

        /// <summary>A sync that resumes after every span of the test, so the crawl lists none of them.</summary>
        internal Task<SyncResult> ResumeAsync(RemoteFake remote)
        {
            _publisher.StateSpanWatermark = LaterEnd.AddDays(30);
            return SyncAsync(remote);
        }

        internal Task<SyncResult> SyncAsync(string remoteSpan) => SyncAsync(new RemoteFake(remoteSpan));

        internal Task<SyncResult> SyncAsync(RemoteFake remote)
        {
            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.Copied).Returns(new NothingCopied());
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(_publisher.Glucose);
            publisher.Setup(p => p.Treatments).Returns(_publisher.Treatments);
            publisher.Setup(p => p.Device).Returns(_publisher.Device);
            publisher.Setup(p => p.Metadata).Returns(_publisher.Metadata);
            publisher.Setup(p => p.State).Returns(_publisher.State);
            var service = new NocturneRemoteConnectorService(
                new HttpClient(remote),
                Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
                NullLogger<NocturneRemoteConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                new RecordLookups(),
                Mock.Of<ITenantAccessor>(),
                TimeProvider.System,
                publisher.Object);
            return service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.StateSpans] }, _config, CancellationToken.None);
        }
    }

    /// <summary>
    /// A remote that lists one state span to a crawl, one ended exclusion to a read of those, and nothing else.
    /// </summary>
    private sealed class RemoteFake(
        string? span = null,
        string? ended = null,
        HttpStatusCode endedStatus = HttpStatusCode.OK,
        HttpStatusCode glucoseStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        internal const string BaseUrl = "https://remote.example";

        /// <summary>The query of each read of the ended exclusions.</summary>
        internal List<string> EndedReads { get; } = [];

        /// <summary>How many times the crawl asked for state spans.</summary>
        internal int Crawls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == NocturneRemoteConstants.ProfileActivations)
                return Task.FromResult(Json("[]"));

            if (uri.AbsolutePath == NocturneRemoteConstants.SensorGlucose && glucoseStatus != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(glucoseStatus));

            var query = HttpUtility.ParseQueryString(uri.Query);
            var endedRead = query["category"] is not null;
            if (endedRead)
                EndedReads.Add(uri.Query);
            else if (uri.AbsolutePath == NocturneRemoteConstants.StateSpans)
                Crawls++;
            if (endedRead && endedStatus != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(endedStatus));

            var listed = endedRead ? ended : span;
            var first = uri.AbsolutePath == NocturneRemoteConstants.StateSpans && query["offset"] == "0";
            return Task.FromResult(Json(first && listed is not null
                ? $$$"""{"data":[{{{listed}}}],"pagination":{"limit":50,"offset":0,"total":1}}"""
                : """{"data":[],"pagination":{"limit":50,"offset":0,"total":0}}"""));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
