using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Migration;

/// <summary>An import and the connector, given one Nightscout page, store the same documents with the same values.</summary>
[Trait("Category", "Unit")]
public class MigrationReadsAsTheConnectorTests
{
    private const string Key = "65f1a2b3c4d5e6f7a8b9c0d1";
    private const string Minted = "65f1a2b3c4d5e6f7a8b9c0d2";
    private const string Dated = "\"created_at\":\"2026-02-02T02:40:00.000Z\"";

    private static readonly DateTimeOffset Now = new(2026, 2, 2, 3, 0, 0, TimeSpan.Zero);

    /// <summary>What is compared of a treatment.</summary>
    private sealed record Read(
        string? Id, string? Identifier, string? EventType, double? Insulin, double? Carbs, double? Amount, double? Rate,
        bool? IsValid, long Mills)
    {
        public static Read Of(Treatment t) =>
            new(t.Id, t.UpstreamIdentifier, t.EventType, t.Insulin, t.Carbs, t.Amount, t.Rate, t.IsValid, t.Mills);
    }

    public static TheoryData<string, string> Pages => new()
    {
        { "a number in a string", $$"""{"_id":"{{Key}}","eventType":"Correction Bolus","insulin":"1.5",{{Dated}}}""" },
        { "a null number", $$"""{"_id":"{{Key}}","eventType":"Meal Bolus","insulin":2,"carbs":null,{{Dated}}}""" },
        { "a boolean in a string", $$"""{"_id":"{{Key}}","eventType":"Note","isValid":"false",{{Dated}}}""" },
        { "no _id", $$"""{"eventType":"Note",{{Dated}}}""" },
        { "an identifier naming another", $$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note",{{Dated}}}""" },
        { "an identifier that is not text", $$"""{"_id":"{{Key}}","identifier":5,"eventType":"Note",{{Dated}}}""" },
        { "an amount without insulin on a bolus", $$"""{"_id":"{{Key}}","eventType":"Correction Bolus","amount":3,{{Dated}}}""" },
        { "an amount without insulin on a temp basal", $$"""{"_id":"{{Key}}","eventType":"Temp Basal","amount":0.4,"rate":0.8,"duration":30,{{Dated}}}""" },
        { "an explicit insulin of zero", $$"""{"_id":"{{Key}}","eventType":"Correction Bolus","insulin":0,{{Dated}}}""" },
        {
            "both copies",
            $$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note",{{Dated}}},{"_id":"{{Key}}","eventType":"Note",{{Dated}}}"""
        },
        {
            "documents that cannot be read",
            $$"""null,{"_id":"b1","boluscalc":[],{{Dated}}},{"_id":{"a":1},"eventType":"Note",{{Dated}}},{"_id":"{{Key}}","eventType":"Note",{{Dated}}}"""
        },
    };

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task Each_page_is_read_alike(string because, string documents)
    {
        var imported = await ImportedAsync($"[{documents}]");
        var pulled = await PulledAsync($"[{documents}]");

        imported.Should().ContainSingle(because);
        pulled.Should().Equal(imported, because);
    }

    private static async Task<List<Read>> ImportedAsync(string body)
    {
        var read = new List<Read>();
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving("/api/v1/treatments.json", body),
            treatmentOutcome: page =>
            {
                read.AddRange(page.Select(Read.Of));
                return new DecompositionResult();
            });

        await MigrationJobHarness.RunAsync(provider, "treatments");
        return read;
    }

    private static async Task<List<Read>> PulledAsync(string body)
    {
        var read = new List<Read>();
        var treatments = new Mock<ITreatmentPublisher>();
        treatments
            .Setup(p => p.PublishTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Treatment>, string, WriteOrigin, CancellationToken>((batch, _, _, _) => read.AddRange(batch.Select(Read.Of)))
            .ReturnsAsync(true);
        treatments
            .Setup(p => p.PublishRecentTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) => batch.Count());
        treatments
            .Setup(p => p.GetStoredTreatmentIdsAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, DateTime>());
        treatments
            .Setup(p => p.GetOpenSpanTreatmentsAsync(
                It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        treatments
            .Setup(p => p.GetClosedSpanTreatmentsAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
        publisher.Setup(p => p.Treatments).Returns(treatments.Object);
        publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
        publisher.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
        publisher.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        using var http = new HttpClient(new MigrationJobHarness.RoutedNightscout(path =>
            MigrationJobHarness.Json(HttpStatusCode.OK, path == "/api/v1/treatments.json" ? body : "[]")));
        var service = new NightscoutConnectorService(
            http,
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            new RecordLookups(),
            SettableTenantAccessor.Resolved(),
            new FakeTimeProvider(Now),
            publisher.Object);

        var result = await service.SyncDataAsync(
            new SyncRequest { From = Now.UtcDateTime.AddHours(-1), DataTypes = [SyncDataType.Boluses] },
            new NightscoutConnectorConfiguration { Url = "https://reads-alike.ns.example", ApiSecret = "secret" },
            CancellationToken.None);

        result.Success.Should().BeTrue();
        return read;
    }
}
