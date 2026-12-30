using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Nightscout.Tests.TestSupport;

/// <summary>
/// A Nightscout that answers a write-back sink's lookups with the documents given and takes its writes, with
/// what the sink did there and what it recorded as sent, in the order it happened.
/// </summary>
internal sealed class HeldUpstream
{
    private readonly RecordingHttpMessageHandler _handler = new();
    private readonly NightscoutConnectorConfiguration _config = new()
    {
        Url = "https://nightscout.example.com",
        ApiSecret = "test-secret-12345",
        WriteBackEnabled = true,
        WriteBackBatchSize = 50,
    };

    public HeldUpstream() => _handler.Respond = Answer;

    private HttpResponseMessage Answer(Uri uri)
    {
        Permits.Add(PrivateAddressPermit.Origins);
        return Refuses(uri) ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                uri.Query.Contains("find[identifier]", StringComparison.Ordinal) ? ByIdentifier
                : uri.Query.Contains("find[_id][$in]", StringComparison.Ordinal) ? ByStringId
                : uri.Query.Contains("find[_id]=", StringComparison.Ordinal) ? ById : "[]"),
        };
    }

    /// <summary>The origins the permit of each request was for.</summary>
    public List<IReadOnlyCollection<string>> Permits { get; } = [];

    public string[] ApprovedOrigins
    {
        init => _config.ApproveOrigins(value);
    }

    public string ById { get; set; } = "[]";

    public string ByIdentifier { get; init; } = "[]";

    public string ByStringId { get; init; } = "[]";

    public Func<Uri, bool> Refuses { get; set; } = _ => false;

    public bool WriteBackEnabled
    {
        init => _config.WriteBackEnabled = value;
    }

    public NightscoutCircuitBreaker Breaker { get; } = new(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));

    public HttpClient Client => new(_handler);

    public IConnectorConfigurationLoader<NightscoutConnectorConfiguration> Configuration
    {
        get
        {
            var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
            loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_config);
            return loader.Object;
        }
    }

    /// <summary>Every request, as its method and its path and query.</summary>
    public IReadOnlyList<string> Requests =>
        [.. _handler.Methods.Zip(_handler.Uris, (method, uri) => $"{method} {Uri.UnescapeDataString(uri.PathAndQuery)}")];

    public IReadOnlyList<string> Writes => [.. Requests.Where(r => !r.StartsWith("GET ", StringComparison.Ordinal))];

    public int Lookups => Requests.Count - Writes.Count;

    /// <summary>The documents of the writes that carried a body.</summary>
    public IReadOnlyList<JsonNode> Bodies => [.. _handler.Bodies.Where(b => b.Length > 0).Select(b => JsonNode.Parse(b)!)];

    /// <summary>What was recorded as being sent, each with how many requests had gone out by then.</summary>
    public List<(WriteBackSentRecord Record, int After)> Sending { get; } = [];

    /// <summary>What was recorded as accepted.</summary>
    public List<WriteBackSentRecord> Sent { get; } = [];

    public TSends Record<TSends>(Action<Mock<TSends>>? setUp = null) where TSends : class, IWriteBackSends
    {
        var sends = SentRecords.Of<TSends>();
        sends.Setup(s => s.RecordSendingAsync(It.IsAny<IReadOnlyList<WriteBackSentRecord>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<WriteBackSentRecord>, CancellationToken>((records, _) =>
                Sending.AddRange(records.Select(r => (r, _handler.RequestCount))))
            .Returns(Task.CompletedTask);
        sends.Setup(s => s.RecordSentAsync(It.IsAny<IReadOnlyList<WriteBackSentRecord>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<WriteBackSentRecord>, CancellationToken>((records, _) => Sent.AddRange(records))
            .Returns(Task.CompletedTask);
        setUp?.Invoke(sends);
        return sends.Object;
    }
}
