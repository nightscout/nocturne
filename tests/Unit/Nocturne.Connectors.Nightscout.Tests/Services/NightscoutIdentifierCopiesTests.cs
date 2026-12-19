using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// A source can hold two copies of one record: the document served under the record's key as its <c>_id</c>,
/// and one that names that key by its <c>identifier</c> alone, under an <c>_id</c> and a time of its own. The
/// pull publishes the <c>_id</c> copy and leaves the other out, whichever order the read serves them in and
/// however often it reads them, above and below the crawl's resume point, for entries, treatments and activity. A
/// copy that names its key by <c>identifier</c> alone is published when no copy under that key is read.
/// </summary>
public class NightscoutIdentifierCopiesTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = Now.AddMinutes(-30);

    private const string Key = "65f1a2b3c4d5e6f7a8b9c0d1";
    private const string Moved = "65f1a2b3c4d5e6f7a8b9c0d2";
    private const string UuidKey = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";

    public static TheoryData<SyncDataType, bool, bool> Pairs()
    {
        var data = new TheoryData<SyncDataType, bool, bool>();
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.Activity })
        {
            foreach (var belowCursor in new[] { false, true })
            {
                data.Add(type, belowCursor, false);
                data.Add(type, belowCursor, true);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task The_id_copy_is_published_and_the_identifier_copy_left_out_on_every_pull(
        SyncDataType type, bool belowCursor, bool idCopyFirst)
    {
        var at = belowCursor ? Now.AddHours(-3) : Now.AddMinutes(-2);
        string[] pair = [Document(type, Key, null, at, 120), Document(type, Moved, Key, at.AddMinutes(-1), 180)];
        var harness = new Harness { Documents = idCopyFirst ? pair : [pair[1], pair[0]] };

        foreach (var _ in Enumerable.Range(0, 2))
            (await harness.PublishedBySyncAsync(type)).Should().NotBeEmpty().And.OnlyContain(id => id == Key);
    }

    [Theory]
    [InlineData(SyncDataType.Glucose, false)]
    [InlineData(SyncDataType.Glucose, true)]
    [InlineData(SyncDataType.Boluses, false)]
    [InlineData(SyncDataType.Boluses, true)]
    [InlineData(SyncDataType.Activity, false)]
    [InlineData(SyncDataType.Activity, true)]
    public async Task An_identifier_copy_with_no_id_copy_in_the_read_is_published(SyncDataType type, bool belowCursor)
    {
        var at = belowCursor ? Now.AddHours(-3) : Now.AddMinutes(-2);
        var harness = new Harness { Documents = [Document(type, Moved, Key, at, 180)] };

        (await harness.PublishedBySyncAsync(type)).Should().NotBeEmpty().And.OnlyContain(id => id == Moved);
    }

    /// <summary>Write-back sends a record under its key as both, so that copy names nothing but itself.</summary>
    [Fact]
    public async Task A_copy_whose_identifier_is_its_own_id_is_published()
    {
        var harness = new Harness { Documents = [Document(SyncDataType.Glucose, Key, Key, Now.AddMinutes(-2), 120)] };

        (await harness.PublishedBySyncAsync(SyncDataType.Glucose)).Should().Equal(Key);
    }

    /// <summary>A uuid key is the same key in either case, as the store holds it.</summary>
    [Fact]
    public async Task A_uuid_key_names_the_id_copy_in_either_case()
    {
        var harness = new Harness
        {
            Documents =
            [
                Document(SyncDataType.Boluses, Moved, UuidKey.ToUpperInvariant(), Now.AddMinutes(-3), 3),
                Document(SyncDataType.Boluses, UuidKey, null, Now.AddMinutes(-2), 1),
            ],
        };

        (await harness.PublishedBySyncAsync(SyncDataType.Boluses)).Should().Equal(UuidKey);
    }

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string Document(SyncDataType type, string id, string? identifier, DateTime at, double value)
    {
        var named = identifier is null ? "" : $"\"identifier\":\"{identifier}\",";
        var ms = new DateTimeOffset(at).ToUnixTimeMilliseconds();
        return type switch
        {
            SyncDataType.Glucose => $$"""{"_id":"{{id}}",{{named}}"type":"sgv","sgv":{{value}},"date":{{ms}},"mills":{{ms}}}""",
            SyncDataType.Boluses => $$"""{"_id":"{{id}}",{{named}}"eventType":"Correction Bolus","insulin":{{value}},"created_at":"{{Iso(at)}}"}""",
            _ => $$"""{"_id":"{{id}}",{{named}}"type":"exercise","duration":{{value}},"created_at":"{{Iso(at)}}"}""",
        };
    }

    private sealed class Harness : HttpMessageHandler
    {
        private readonly string _url = $"https://{Guid.NewGuid():N}.ns.example";
        private readonly InMemoryConnectorStateStore _state = new()
        {
            Resume =
            {
                ["EntriesFullReconcile"] = Now.AddMinutes(-10),
                ["TreatmentsFullReconcile"] = Now.AddMinutes(-10),
                ["ActivityFullReconcile"] = Now.AddMinutes(-10),
            },
        };

        public string[] Documents { get; init; } = [];

        private List<string?> Published { get; } = [];

        /// <summary>The ids as the source served them, of what one sync's crawl and recent path offered the store.</summary>
        public async Task<List<string?>> PublishedBySyncAsync(SyncDataType type)
        {
            Published.Clear();
            var result = await NewService().SyncDataAsync(
                new SyncRequest { From = From, DataTypes = [type] },
                new NightscoutConnectorConfiguration { Url = _url, ApiSecret = "secret" },
                CancellationToken.None);
            result.Success.Should().BeTrue();
            return [.. Published];
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            var read = url.Contains("?count=1000", StringComparison.Ordinal) && !url.Contains("find[_id]", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"[{(read ? string.Join(",", Documents) : "")}]", Encoding.UTF8, "application/json"),
            });
        }

        private void Record<T>(IEnumerable<T> batch) where T : ProcessableDocumentBase =>
            Published.AddRange(batch.Select(d => d.Id));

        private NightscoutConnectorService NewService()
        {
            var glucose = new Mock<IGlucosePublisher>();
            glucose
                .Setup(p => p.PublishEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Entry>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Record(batch))
                .ReturnsAsync(true);
            glucose
                .Setup(p => p.PublishRecentEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Entry>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Record(batch))
                .ReturnsAsync((IEnumerable<Entry> batch, string _, WriteOrigin _, CancellationToken _) => batch.Count());
            glucose
                .Setup(p => p.GetStoredEntryIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, DateTime>());

            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.PublishTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Treatment>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Record(batch))
                .ReturnsAsync(true);
            treatments
                .Setup(p => p.PublishRecentTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Treatment>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Record(batch))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) => batch.Count());
            treatments
                .Setup(p => p.GetStoredTreatmentIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, DateTime>());
            treatments
                .Setup(p => p.GetOpenSpanTreatmentsAsync(It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var metadata = new Mock<IMetadataPublisher>();
            metadata
                .Setup(p => p.PublishActivityAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Activity>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Record(batch))
                .ReturnsAsync(true);
            metadata
                .Setup(p => p.PublishRecentActivityAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Activity>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => Record(batch))
                .ReturnsAsync((IEnumerable<Activity> batch, string _, WriteOrigin _, CancellationToken _) => batch.Count());
            metadata
                .Setup(p => p.GetStoredActivityIdsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, DateTime>());

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(glucose.Object);
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);
            publisher.Setup(p => p.State).Returns(_state);

            var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
            registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

            return new NightscoutConnectorService(
                new HttpClient(this),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                new NightscoutLookups(),
                SettableTenantAccessor.Resolved(),
                new FakeTimeProvider(Now),
                publisher.Object);
        }
    }
}
