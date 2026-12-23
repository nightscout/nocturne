using System.Text.Json;
using System.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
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
        publisher.SetupGet(p => p.State).Returns(new InMemoryConnectorStateStore());
        _service = new NocturneRemoteConnectorService(
            new HttpClient(new FakeHttpHandler(Answer)),
            Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
            NullLogger<NocturneRemoteConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            TimeProvider.System,
            publisher.Object);
    }

    public void Dispose() => _store.Dispose();

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath != NocturneRemoteConstants.TempBasals)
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

    private static object Span(char name, double minute, TempBasalOriginEvidence? evidence = null) => new Dictionary<string, object?>
    {
        ["id"] = IdOf(name),
        ["startTimestamp"] = Noon.AddMinutes(minute),
        ["endTimestamp"] = Noon.AddMinutes(minute + 5),
        ["rate"] = 1.5,
        ["origin"] = TempBasalOrigin.Algorithm,
        ["originEvidence"] = evidence,
        ["device"] = "Trio",
        ["legacyId"] = $"treatment-{name}",
    };

    /// <summary>Syncs the whole history of a remote that lists <paramref name="spans"/> in this order.</summary>
    private async Task SyncAsync(params object[] spans)
    {
        _remote = [.. spans];
        _pages = 0;
        var result = await _service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.TempBasals], From = Noon.AddHours(-1), To = Noon.AddHours(5) },
            new NocturneRemoteConnectorConfiguration { Url = "https://remote.example", AccessToken = "token", MaxCount = 2 },
            CancellationToken.None);
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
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
    [InlineData('A')]
    [InlineData('C')]
    [InlineData('E')]
    public async Task A_span_the_remote_replaced_is_deleted_when_its_start_is_read_whole(char replaced)
    {
        List<(char Name, int Minute)> spans = [('A', 50), ('B', 40), ('C', 40), ('D', 20), ('E', 10)];
        await SyncAsync([.. spans.Select(s => Span(s.Name, s.Minute))]);

        await SyncAsync([.. spans.Select(s => Span(s.Name == replaced ? 'Z' : s.Name, s.Minute))]);

        (await DeletedAsync()).Should().Be($"{replaced}");
        (await LiveAsync()).Should().HaveLength(5).And.Contain("Z");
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
}
