using System.Globalization;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Migration;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A source can serve a record under its <c>_id</c> and a copy that names it by <c>identifier</c> on different
/// pages of one import. The <c>_id</c> copy is the last one stored whichever page it is on: a later identifier
/// copy is left out, and an earlier one is written over.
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
    public async Task The_id_copy_is_the_last_stored_whichever_page_serves_it(bool idCopyNewer, string[] stored)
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
}
