using System.Globalization;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Migration;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A source can serve a record under its <c>_id</c> and a copy that names it by <c>identifier</c> on different
/// pages of one import. The <c>_id</c> copy is the record, so an identifier copy that comes after it is left out,
/// and one that comes before it waits for it until the read is a day further back or the part of the range ends. The
/// parts share no wait: an identifier copy in the recent part is stored before the older part is read.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationIdentifierCopiesTests
{
    private const string Key = "65f1a2b3c4d5e6f7a8b9c0d1";
    private const string Minted = "65f1a2b3c4d5e6f7a8b9c0d2";

    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Serves each document only to a read whose range holds its date, as Nightscout does.</summary>
    private static HttpResponseMessage Answer(Uri uri, IEnumerable<(DateTimeOffset At, string Document)> documents)
    {
        if (uri.AbsolutePath != "/api/v1/entries.json")
            return MigrationJobHarness.Json(HttpStatusCode.NotFound);

        var query = Uri.UnescapeDataString(uri.Query);
        var from = Bound("find[date][$gte]=") ?? long.MinValue;
        var to = Bound("find[date][$lte]=") ?? long.MaxValue;
        return MigrationJobHarness.Json(HttpStatusCode.OK, "[" + string.Join(',', documents
            .Where(d => d.At.ToUnixTimeMilliseconds() >= from && d.At.ToUnixTimeMilliseconds() <= to)
            .Select(d => d.Document)) + "]");

        long? Bound(string marker)
        {
            var at = query.IndexOf(marker, StringComparison.Ordinal);
            return at < 0 ? null : long.Parse(query[(at + marker.Length)..].Split('&')[0], CultureInfo.InvariantCulture);
        }
    }

    [Theory]
    [InlineData(true, new[] { Key })]
    [InlineData(false, new[] { Minted, Key })]
    public async Task Across_the_parts_of_the_range_only_a_later_identifier_copy_is_left_out(bool idCopyNewer, string[] stored)
    {
        var recent = Now.AddDays(-1);
        var old = Now.AddDays(-100);
        (DateTimeOffset At, string Document)[] documents =
        [
            Document(idCopyNewer ? recent : old, $"\"_id\":\"{Key}\""),
            Document(idCopyNewer ? old : recent, $"\"_id\":\"{Minted}\",\"identifier\":\"{Key}\""),
        ];
        var pages = new List<string?>();
        var marked = new List<bool>();
        await using var provider = MigrationJobHarness.BuildProvider(
            new MigrationJobHarness.RoutedNightscoutWithQuery(uri => Answer(uri, documents)),
            entryOutcome: page =>
            {
                pages.AddRange(page.Select(e => e.Id));
                marked.Add(NightscoutImport.IsUnderWay);
                return new DecompositionResult();
            });

        var status = await MigrationJobHarness.RunAsync(
            provider, onCreated: null, ["entries"], time: new FakeTimeProvider(Now), readFirst: MigrationJob.RecentSpan);

        pages.Should().Equal(stored);
        marked.Should().NotBeEmpty().And.OnlyContain(m => m);
        NightscoutImport.IsUnderWay.Should().BeFalse("the mark ends with the page");
        status.CollectionProgress["entries"].DocumentsMigrated.Should().Be(2, "a copy left out needs no further work");
        status.CollectionProgress["entries"].DocumentsFailed.Should().Be(0);

        static (DateTimeOffset, string) Document(DateTimeOffset at, string ids) =>
            (at, $"{{{ids},\"type\":\"sgv\",\"sgv\":120,\"date\":{at.ToUnixTimeMilliseconds()}}}");
    }

    /// <summary>
    /// A Nightscout that holds device statuses, given newest first, and serves those under the read's upper bound up
    /// to its count. Every page asked for is added to <paramref name="log"/>.
    /// </summary>
    private static MigrationJobHarness.RoutedNightscoutWithQuery Statuses(
        List<string> log, IReadOnlyList<(DateTimeOffset At, string Id, string? Identifier)> held) => new(uri =>
    {
        if (uri.AbsolutePath != "/api/v1/devicestatus.json")
            return MigrationJobHarness.Json(HttpStatusCode.NotFound);

        log.Add("page");
        var query = Uri.UnescapeDataString(uri.Query);
        var until = Value("find[created_at][$lte]=");
        return MigrationJobHarness.Json(HttpStatusCode.OK, "[" + string.Join(',', held
            .Where(d => string.CompareOrdinal(Written(d.At), until) <= 0)
            .Take(int.Parse(Value("count="), CultureInfo.InvariantCulture))
            .Select(d => $"{{\"_id\":\"{d.Id}\",{(d.Identifier is null ? "" : $"\"identifier\":\"{d.Identifier}\",")}\"created_at\":\"{Written(d.At)}\"}}")) + "]");

        string Value(string marker) =>
            query[(query.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..].Split('&')[0];

        static string Written(DateTimeOffset at) =>
            at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    });

    /// <summary>A page of device statuses a minute apart, less one.</summary>
    private static IEnumerable<(DateTimeOffset At, string Id, string? Identifier)> PageLessOne() =>
        Enumerable.Range(1, MigrationJob.DeviceStatusPageSize - 1).Select(i => (Now.AddMinutes(-i), $"s{i}", (string?)null));

    private static async Task<(List<string> Log, CollectionProgress Progress)> ImportStatusesAsync(
        IReadOnlyList<(DateTimeOffset At, string Id, string? Identifier)> held, DateTimeOffset? start = null)
    {
        var log = new List<string>();
        await using var provider = MigrationJobHarness.BuildProvider(
            Statuses(log, held),
            deviceStatusOutcome: page =>
            {
                log.AddRange(page.Select(d => d.Id!));
                return new DecompositionResult();
            });

        var status = await MigrationJobHarness.RunAsync(
            provider, onCreated: null, ["devicestatus"], time: new FakeTimeProvider(Now), startDate: start?.UtcDateTime);

        return (log, status.CollectionProgress["devicestatus"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    [InlineData(23 * 60)]
    public async Task An_identifier_copy_at_the_edge_of_a_page_waits_for_the_id_copy_on_the_next(int minutesApart)
    {
        var at = Now.AddMinutes(-MigrationJob.DeviceStatusPageSize);

        var (log, progress) = await ImportStatusesAsync(
            [.. PageLessOne(), (at, Minted, Key), (at.AddMinutes(-minutesApart), Key, null)]);

        log.Should().Contain(Key).And.NotContain(Minted);
        progress.DocumentsMigrated.Should().Be(MigrationJob.DeviceStatusPageSize + 1);
        progress.DocumentsFailed.Should().Be(0);
        progress.ProgressPercentage.Should().Be(100);
    }

    /// <summary>
    /// The read reaches hours past each end of the range, so it is served a record the import turns away. The copy
    /// inside the range is then all the import has of it.
    /// </summary>
    [Fact]
    public async Task An_identifier_copy_is_stored_when_its_record_is_dated_before_the_start()
    {
        var start = Now.AddDays(-2);

        var (log, progress) = await ImportStatusesAsync(
            [(start.AddHours(1), Minted, Key), (start.AddHours(-1), Key, null)], start);

        log.Where(l => l != "page").Should().Equal(Minted);
        progress.DocumentsMigrated.Should().Be(1);
        progress.DocumentsFailed.Should().Be(0);
    }

    [Fact]
    public async Task An_identifier_copy_whose_id_copy_never_comes_is_stored_once()
    {
        var at = Now.AddMinutes(-MigrationJob.DeviceStatusPageSize);

        var (log, progress) = await ImportStatusesAsync(
            [.. PageLessOne(), (at, Minted, Key), (at.AddMinutes(-1), "older", null)]);

        log.Where(l => l == Minted).Should().ContainSingle();
        log.IndexOf(Minted).Should().BeGreaterThan(log.LastIndexOf("page"), "it waited for the page after its own");
        progress.DocumentsMigrated.Should().Be(MigrationJob.DeviceStatusPageSize + 1);
    }

    /// <summary>Every document of a source that mints an <c>_id</c> for each upload names another.</summary>
    [Fact]
    public async Task An_identifier_copy_is_stored_once_the_read_is_a_day_past_it()
    {
        const int documents = 3 * MigrationJob.DeviceStatusPageSize;

        var (log, progress) = await ImportStatusesAsync(
            [.. Enumerable.Range(1, documents).Select(i => (Now.AddMinutes(-i), $"m{i}", (string?)$"k{i}"))]);

        log.Where(l => l != "page").Should().OnlyHaveUniqueItems().And.HaveCount(documents);
        log.IndexOf("m1").Should().BeLessThan(log.LastIndexOf("page"), "the newest does not wait for the end of the collection");
        progress.DocumentsMigrated.Should().Be(documents);
    }

    /// <summary>A collection that fails is not read again, so what waited is stored before the failure is recorded.</summary>
    [Fact]
    public async Task An_identifier_copy_that_waits_when_a_later_page_fails_is_stored()
    {
        var stored = new List<string?>();
        var pages = 0;
        var log = new List<string>();
        using var source = new HttpClient(Statuses(log, [.. PageLessOne(), (Now.AddDays(-0.9), Minted, Key)]));
        await using var provider = MigrationJobHarness.BuildProvider(
            new MigrationJobHarness.RoutedNightscoutWithQuery(uri =>
                uri.AbsolutePath == "/api/v1/devicestatus.json" && ++pages > 1
                    ? MigrationJobHarness.Json(HttpStatusCode.BadRequest)
                    : source.GetAsync(uri).GetAwaiter().GetResult()),
            deviceStatusOutcome: page =>
            {
                stored.AddRange(page.Select(d => d.Id));
                return new DecompositionResult();
            });

        var status = await MigrationJobHarness.RunAsync(
            provider, onCreated: null, ["devicestatus"], time: new FakeTimeProvider(Now));

        stored.Should().Contain(Minted);
        status.CollectionProgress["devicestatus"].FailureCause.Should().NotBeNull();
        status.CollectionProgress["devicestatus"].DocumentsMigrated.Should().Be(MigrationJob.DeviceStatusPageSize);
    }
}
