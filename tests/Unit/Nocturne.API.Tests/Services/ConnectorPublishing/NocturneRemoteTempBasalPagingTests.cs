using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Multitenancy;
using System.Text.Json;
using System.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Temp basals crawled from a remote Nocturne, newest first and a page at a time, through the connector into the
/// store. A page deletes only what it can tell the remote removed.
/// </summary>
/// <remarks>A span is named by a letter and starts at a minute of <see cref="Noon"/>. A page holds two spans.</remarks>
[Trait("Category", "Unit")]
public sealed class NocturneRemoteTempBasalPagingTests : IDisposable
{
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();
    private readonly NocturneRemoteConnectorService _service;
    private List<object> _remote = [];

    /// <summary>Runs after each page of temp basals the remote serves, with the number served so far.</summary>
    private Action<int>? _afterPage;

    private int _pages;

    public NocturneRemoteTempBasalPagingTests()
    {
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Treatments).Returns(_store.Publisher);
        var device = new Mock<IDevicePublisher>();
        device.SetReturnsDefault(Task.FromResult<MirroredRows?>(MirroredRows.None));
        publisher.SetupGet(p => p.Device).Returns(device.Object);
        publisher.SetupGet(p => p.State).Returns(new InMemoryConnectorStateStore());
        _service = new NocturneRemoteConnectorService(
            new HttpClient(new FakeHttpHandler(Answer)),
            Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
            NullLogger<NocturneRemoteConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new RecordLookups(),
            Mock.Of<ITenantAccessor>(),
            TimeProvider.System,
            publisher.Object);
    }

    public void Dispose() => _store.Dispose();

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath is NocturneRemoteConstants.PatientInsulins or NocturneRemoteConstants.PatientDevices)
            return FakeHttpHandler.Json("[]");
        if (request.RequestUri.AbsolutePath != NocturneRemoteConstants.TempBasals)
            return FakeHttpHandler.Json("""{"data":[],"pagination":{"limit":1,"offset":0,"total":0}}""");

        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var (limit, offset) = (int.Parse(query["limit"]!), int.Parse(query["offset"]!));
        var answer = FakeHttpHandler.Json(JsonSerializer.Serialize(new
        {
            data = _remote.Skip(offset).Take(limit),
            pagination = new { limit, offset, total = _remote.Count },
        }));
        _afterPage?.Invoke(++_pages);
        return answer;
    }

    private static Guid IdOf(char name) => new($"0190a000-0000-7000-8000-0000000000{(int)name:x2}");

    private static object Span(
        char name, double minute, TempBasalOriginEvidence? evidence = null,
        TempBasalOrigin origin = TempBasalOrigin.Algorithm, Guid? snapshot = null) => new Dictionary<string, object?>
        {
            ["id"] = IdOf(name),
            ["startTimestamp"] = Noon.AddMinutes(minute),
            ["endTimestamp"] = Noon.AddMinutes(minute + 5),
            ["rate"] = 1.5,
            ["origin"] = origin,
            ["originEvidence"] = evidence,
            ["apsSnapshotId"] = snapshot,
            ["device"] = "Trio",
            ["legacyId"] = $"treatment-{name}",
        };

    /// <summary>Syncs the whole history of a remote that lists <paramref name="spans"/> in this order.</summary>
    private Task SyncAsync(params object[] spans) => SyncAsync(succeeds: true, spans);

    private async Task SyncAsync(bool succeeds, params object[] spans)
    {
        _remote = [.. spans];
        _pages = 0;
        var result = await _service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.TempBasals], From = Noon.AddHours(-1), To = Noon.AddHours(5) },
            new NocturneRemoteConnectorConfiguration { Url = "https://remote.example", AccessToken = "token", MaxCount = 2 },
            CancellationToken.None);
        result.Success.Should().Be(succeeds, string.Join("; ", result.Errors));
    }

    private Task<List<TempBasalEntity>> RowsAsync() =>
        _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking().ToListAsync();

    private async Task<string> LiveAsync() =>
        string.Concat((await RowsAsync()).Where(row => row.DeletedAt is null).Select(NameOf).Order());

    private async Task<string> DeletedAsync() =>
        string.Concat((await RowsAsync()).Where(row => row.DeletedAt is not null).Select(NameOf).Order());

    private static char NameOf(TempBasalEntity row) => (char)Guid.Parse(row.LegacyId!).ToByteArray()[^1];

    [Theory]
    [InlineData(30, 20, 20, 10)]
    [InlineData(20, 20, 20, 10)]
    [InlineData(30, 20, 20, 20)]
    [InlineData(20, 20, 20, 20)]
    [InlineData(20, 20, 20, 20, 20)]
    public async Task Spans_of_one_start_on_several_pages_keep_their_rows(params int[] minutes)
    {
        object[] remote = [.. minutes.Select((minute, i) => Span((char)('A' + i), minute))];
        await SyncAsync(remote);
        var first = (await RowsAsync()).Select(row => row.Id).ToList();

        await SyncAsync(remote);

        var rows = await RowsAsync();
        rows.Should().HaveCount(minutes.Length).And.OnlyContain(row => row.DeletedAt == null);
        rows.Select(row => row.Id).Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task A_span_repeated_on_the_next_page_by_a_new_one_at_the_top_deletes_none_beside_it()
    {
        object[] remote = [Span('A', 30), Span('B', 30), Span('C', 10)];
        await SyncAsync(remote);

        _afterPage = page =>
        {
            if (page == 1)
                _remote.Insert(0, Span('N', 40));
        };
        await SyncAsync(remote);

        (await DeletedAsync()).Should().BeEmpty();
        (await LiveAsync()).Should().Be("ABC");
    }

    [Theory]
    [InlineData('A', 50, 40, 40, 20, 10)]
    [InlineData('B', 50, 40, 40, 20, 10)]
    [InlineData('C', 50, 40, 40, 20, 10)]
    [InlineData('D', 50, 40, 40, 20, 10)]
    [InlineData('E', 50, 40, 40, 20, 10)]
    [InlineData('B', 50, 40, 30, 20)]
    [InlineData('D', 50, 40, 30, 20)]
    [InlineData('A', 40, 40, 30)]
    [InlineData('A', 40, 40, 40, 40, 30)]
    [InlineData('D', 40, 40, 40, 40)]
    public async Task A_span_the_remote_replaced_is_deleted(char replaced, params int[] minutes)
    {
        await SyncAsync([.. minutes.Select((minute, i) => Span((char)('A' + i), minute))]);

        await SyncAsync([.. minutes.Select((minute, i) => Span('A' + i == replaced ? 'Z' : (char)('A' + i), minute))]);

        (await DeletedAsync()).Should().Be($"{replaced}");
        (await LiveAsync()).Should().HaveLength(minutes.Length).And.Contain("Z");
    }

    [Fact]
    public async Task A_span_the_remote_no_longer_has_at_the_start_a_page_ended_in_is_deleted()
    {
        await SyncAsync(Span('A', 50), Span('B', 40), Span('C', 40), Span('D', 20));

        await SyncAsync(Span('A', 50), Span('B', 40), Span('D', 20));

        (await DeletedAsync()).Should().Be("C");
        (await LiveAsync()).Should().Be("ABD");
    }

    [Fact]
    public async Task A_crawl_that_fails_after_a_page_deletes_none_at_the_start_the_page_ended_in()
    {
        object[] remote = [Span('A', 50), Span('B', 40), Span('C', 40), Span('D', 20)];
        await SyncAsync(remote);

        _afterPage = page =>
        {
            if (page == 2)
                throw new HttpRequestException("remote gone");
        };
        await SyncAsync(succeeds: false, Span('A', 50), Span('B', 40), Span('D', 20));

        (await DeletedAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(TempBasalOriginEvidence.Uploader, TempBasalOriginEvidence.Uploader, false)]
    [InlineData(TempBasalOriginEvidence.Uncorroborated, TempBasalOriginEvidence.Uploader, false)]
    [InlineData(null, TempBasalOriginEvidence.Uploader, false)]
    [InlineData(TempBasalOriginEvidence.Snapshot, TempBasalOriginEvidence.Snapshot, false)]
    [InlineData(TempBasalOriginEvidence.OtherDevice, TempBasalOriginEvidence.OtherDevice, false)]
    [InlineData(TempBasalOriginEvidence.Reported, TempBasalOriginEvidence.Reported, true)]
    public async Task The_origin_of_an_imported_span_stays_open_until_a_source_or_a_snapshot_has_settled_it(
        TempBasalOriginEvidence? sent, TempBasalOriginEvidence stored, bool automatic)
    {
        await SyncAsync(Span('A', 10, sent));

        var row = (await RowsAsync()).Should().ContainSingle().Subject;
        row.Origin.Should().Be(nameof(TempBasalOrigin.Algorithm));
        row.OriginEvidence.Should().Be(stored.ToString());
        (row.AdditionalPropertiesJson?.Contains(TempBasalAutomaticFlag.Field) ?? false).Should().Be(automatic);
    }

    [Theory]
    [InlineData(TempBasalOriginEvidence.Uploader, TempBasalOrigin.Algorithm, TempBasalOriginEvidence.Snapshot)]
    [InlineData(TempBasalOriginEvidence.Uncorroborated, TempBasalOrigin.Algorithm, TempBasalOriginEvidence.Snapshot)]
    [InlineData(TempBasalOriginEvidence.Reported, TempBasalOrigin.Manual, TempBasalOriginEvidence.Reported)]
    public async Task A_span_the_remote_links_to_a_snapshot_is_the_loops_unless_its_source_stated_an_origin(
        TempBasalOriginEvidence sent, TempBasalOrigin origin, TempBasalOriginEvidence stored)
    {
        await SyncAsync(Span('A', 10, sent, TempBasalOrigin.Manual, Guid.CreateVersion7()));

        var row = (await RowsAsync()).Should().ContainSingle().Subject;
        row.Origin.Should().Be(origin.ToString());
        row.OriginEvidence.Should().Be(stored.ToString());
        row.ApsSnapshotId.Should().BeNull();
    }
}
