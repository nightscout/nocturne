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
        var sync = new MyLifeSyncService(
            new MyLifeSoapClient(new HttpClient(service), NullLogger<MyLifeSoapClient>.Instance),
            NullLogger<MyLifeSyncService>.Instance);

        var batches = new List<MyLifeMonthBatch>();
        await foreach (var batch in sync.FetchEventsPerMonthAsync(
            "https://example.com", "token", "patient-1", Utc(since), Utc(until), CancellationToken.None))
            batches.Add(batch);

        service.Asked.Should().Equal(months);
        batches.Select(b => b.Month).Should().Equal(months);
        batches.SelectMany(b => b.Events.Select(e => e.EventId)).Should().Equal(months.SelectMany(m => new[] { $"{m}-a", $"{m}-b" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMonthWhoseAnswerIsNoArchive_IsNamedAsUnreadable(bool faults)
    {
        var sync = new MyLifeSyncService(
            new MyLifeSoapClient(new HttpClient(new MonthService { NoArchive = "202602", Faults = faults }), NullLogger<MyLifeSoapClient>.Instance),
            NullLogger<MyLifeSyncService>.Instance);

        var batches = new List<MyLifeMonthBatch>();
        await foreach (var batch in sync.FetchEventsPerMonthAsync(
            "https://example.com", "token", "patient-1", Utc("2026-01-10"), Utc("2026-03-10"), CancellationToken.None))
            batches.Add(batch);

        batches.Where(batch => batch.Unreadable is not null).Select(batch => batch.Month).Should().Equal("202602");
        batches.Select(batch => batch.Events.Count).Should().Equal(2, 0, 2);
    }

    /// <summary>An answer without a result is how a month with nothing in it can look.</summary>
    [Fact]
    public async Task AMonthWithoutAResult_IsNotUnreadable()
    {
        var sync = new MyLifeSyncService(
            new MyLifeSoapClient(new HttpClient(new SoapStubHandler(loginSucceeds: true)), NullLogger<MyLifeSoapClient>.Instance),
            NullLogger<MyLifeSyncService>.Instance);

        var batches = new List<MyLifeMonthBatch>();
        await foreach (var batch in sync.FetchEventsPerMonthAsync(
            "https://example.com", "token", "patient-1", Utc("2026-01-10"), Utc("2026-03-10"), CancellationToken.None))
            batches.Add(batch);

        batches.Should().NotContain(batch => batch.Unreadable != null || batch.Events.Count > 0);
    }

    private static DateTime Utc(string day) => DateTime.SpecifyKind(DateTime.Parse(day, CultureInfo.InvariantCulture), DateTimeKind.Utc);

    /// <summary>Reads the month by the exact name of its element, as the service does.</summary>
    private sealed class MonthService : HttpMessageHandler
    {
        private static readonly XNamespace Service = "http://tempuri.org/";

        public List<string?> Asked { get; } = [];

        /// <summary>The month answered with something that is no archive, or null.</summary>
        public string? NoArchive { get; init; }

        /// <summary>Whether that answer is a fault instead.</summary>
        public bool Faults { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var month = body.Descendants(Service + "month").SingleOrDefault()?.Value;
            Asked.Add(month);
            var archive = month == NoArchive ? MyLifeArchives.EncryptedBytes("no archive"u8.ToArray()) : MyLifeArchives.Encrypted($$"""[{"EventId":"{{month}}-a"}]""", $$"""[{"EventId":"{{month}}-b"}]""");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    month == NoArchive && Faults
                        ? "<Envelope><Body><Fault/></Body></Envelope>"
                        : $"<Envelope><Body><SyncEventsResult>{archive}</SyncEventsResult></Body></Envelope>", Encoding.UTF8, "text/xml"),
            };
        }
    }
}
