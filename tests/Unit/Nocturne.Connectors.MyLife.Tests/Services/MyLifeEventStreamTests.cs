using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.MyLife.Services;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>The months a window asks the service for, and the events read from the encrypted archives it answers with.</summary>
[Trait("Category", "Unit")]
public class MyLifeEventStreamTests
{
    [Theory]
    [InlineData("2026-03-10", "2026-03-10", "202603")]
    [InlineData("2026-01-31", "2026-03-01", "202601", "202602", "202603")]
    [InlineData("2025-11-15", "2026-01-02", "202511", "202512", "202601")]
    public async Task EveryMonthOfTheWindowIsAskedForOnce_AndEveryFileOfItsArchiveIsRead(
        string since, string until, params string[] months)
    {
        var service = new MonthService();

        var batches = await ReadAsync(service, since, until);

        service.Asked.Should().Equal(months);
        batches.Select(b => b.Month).Should().Equal(months);
        batches.SelectMany(b => b.Events.Select(e => e.EventId)).Should().Equal(months.SelectMany(m => new[] { $"{m}-a", $"{m}-b" }));
    }

    [Fact]
    public async Task AMonthAndAFileWithNothingInThemEndNothing()
    {
        var service = new MonthService { EmptyMonth = "202601", FirstFile = "null" };

        var batches = await ReadAsync(service, "2026-01-10", "2026-03-10");

        service.Asked.Should().Equal("202601", "202602", "202603");
        batches.SelectMany(b => b.Events.Select(e => e.EventId)).Should().Equal("202602-b", "202603-b");
    }

    [Fact]
    public async Task ThePumpSettingsAreReadFromTheirArchive()
    {
        var readouts = await SyncOf(new MonthService())
            .FetchPumpSettingsAsync("https://example.com", "token", "patient-1", CancellationToken.None);

        readouts.Select(r => r.Id).Should().Equal("readout-1");
    }

    private static MyLifeSyncService SyncOf(MonthService service) => new(
        new MyLifeSoapClient(new HttpClient(service), NullLogger<MyLifeSoapClient>.Instance),
        NullLogger<MyLifeSyncService>.Instance);

    private static async Task<List<MyLifeMonthBatch>> ReadAsync(MonthService service, string since, string until)
    {
        var batches = new List<MyLifeMonthBatch>();
        await foreach (var batch in SyncOf(service).FetchEventsPerMonthAsync(
            "https://example.com", "token", "patient-1", Utc(since), Utc(until), CancellationToken.None))
            batches.Add(batch);
        return batches;
    }

    private static DateTime Utc(string day) => DateTime.SpecifyKind(DateTime.Parse(day, CultureInfo.InvariantCulture), DateTimeKind.Utc);

    /// <summary>Reads the month by the exact name of its element, as the service does.</summary>
    private sealed class MonthService : HttpMessageHandler
    {
        private static readonly XNamespace Service = "http://tempuri.org/";

        public List<string?> Asked { get; } = [];

        /// <summary>The month that is answered with no archive, or null.</summary>
        public string? EmptyMonth { get; init; }

        /// <summary>What the first file of each month holds, or null for one event.</summary>
        public string? FirstFile { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (body.Descendants(Service + "SyncPumpSettings").Any())
                return Answer($"<SyncPumpSettingsResult>{MyLifeArchives.Encrypted("null", """[{"Id":"readout-1"}]""")}</SyncPumpSettingsResult>");

            var month = body.Descendants(Service + "month").SingleOrDefault()?.Value;
            Asked.Add(month);
            if (month == EmptyMonth)
                return Answer("<SyncEventsResult />");

            var archive = MyLifeArchives.Encrypted(FirstFile ?? $$"""[{"EventId":"{{month}}-a"}]""", $$"""[{"EventId":"{{month}}-b"}]""");
            return Answer($"<SyncEventsResult>{archive}</SyncEventsResult>");
        }

        private static HttpResponseMessage Answer(string result) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"<Envelope><Body>{result}</Body></Envelope>", Encoding.UTF8, "text/xml"),
        };
    }
}
