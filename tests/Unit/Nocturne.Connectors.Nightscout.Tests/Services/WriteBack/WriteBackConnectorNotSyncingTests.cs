using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// A tenant whose connector does not sync sends nothing, on an instance whose own settings name a Nightscout and
/// turn write-back on. The settings are loaded as a request loads them.
/// </summary>
[Trait("Category", "Unit")]
public class WriteBackConnectorNotSyncingTests
{
    private const string TreatmentId = "65a1b2c3d4e5f60718293a4b";

    private readonly RecordingHttpMessageHandler _upstream = new()
    {
        Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") },
    };

    private ConnectorConfigurationResponse? _stored;

    public static TheoryData<string> NotSyncing => ["off", "never set up", "unreadable settings", "unreadable address"];

    private void Store(string state) => _stored = state switch
    {
        "on" => Row("{\"enabled\":true}"),
        "off" => Row("{\"enabled\":false}"),
        "never set up" => null,
        "unreadable settings" => Row("[]"),
        "unreadable address" => Row("{\"enabled\":true}", "url"),
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static ConnectorConfigurationResponse Row(string json, params string[] unreadable) =>
        new() { ConnectorName = "Nightscout", Configuration = JsonDocument.Parse(json), UnreadableAddresses = unreadable };

    private ConnectorConfigurationLoader<NightscoutConnectorConfiguration> Loader()
    {
        var service = new Mock<IConnectorConfigurationService>();
        service.Setup(s => s.GetConfigurationAsync("Nightscout", It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored);
        service.Setup(s => s.GetSecretsAsync("Nightscout", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var instance = new NightscoutConnectorConfiguration
        {
            Url = "https://instance.example.com",
            ApiSecret = "test-secret-12345",
            WriteBackEnabled = true,
        };
        return new(
            new ConnectorRegistration<NightscoutConnectorConfiguration>(instance, "Nightscout"), service.Object,
            NullLogger<ConnectorConfigurationLoader<NightscoutConnectorConfiguration>>.Instance, TimeProvider.System);
    }

    private NightscoutEntryWriteBackSink Entries()
    {
        var keys = SentRecords.Of<IDecomposedEntryKeys>();
        keys.Setup(k => k.GetRowsOfDeleteAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) => [.. ids.Select(id => new RowOfDelete(Guid.NewGuid(), id))]);
        keys.Setup(k => k.GetSentDocumentsOfDeletedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SentDocument(Reading.Id!, IsNocturnes: true)]);
        keys.Setup(k => k.GetRetypedAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<string>());
        return new(
            new HttpClient(_upstream), Loader(), new NightscoutCircuitBreaker(TimeProvider.System), Mock.Of<ITenantAccessor>(),
            keys.Object, NullLogger<NightscoutEntryWriteBackSink>.Instance);
    }

    private NightscoutTreatmentWriteBackSink Treatments() => new(
        new HttpClient(_upstream), Loader(), new NightscoutCircuitBreaker(TimeProvider.System), Mock.Of<ITenantAccessor>(),
        SentRecords.None, NullLogger<NightscoutTreatmentWriteBackSink>.Instance);

    private static Entry Reading => new() { Id = "65a1b2c3d4e5f60718293a4c", Type = "sgv", Sgv = 120, Mills = 1_760_000_000_000 };

    private static Treatment Bolus => new()
    {
        LegacyId = TreatmentId,
        EventType = "Correction Bolus",
        Insulin = 1,
        Mills = 1_760_000_000_000,
    };

    private async Task<Dictionary<string, int>> RequestsPerActAsync()
    {
        var acts = new Dictionary<string, Func<Task>>
        {
            ["create one"] = () => Entries().OnCreatedAsync(Reading),
            ["create many"] = () => Entries().OnCreatedAsync([Reading]),
            ["edit"] = () => Entries().OnUpdatedAsync(Reading),
            ["delete"] = () => Entries().DeletingAsync([Reading.Id!], () => Task.FromResult(true), d => d),
            ["treatment create"] = () => Treatments().OnCreatedAsync([Bolus]),
            ["treatment edit"] = () => Treatments().OnUpdatedAsync(Bolus),
            ["treatment delete"] = () => Treatments().DeleteUpstreamAsync(Bolus, [new(TreatmentId, IsNocturnes: true)]),
            ["treatment absorb"] = () => Treatments().AbsorbAsync(Bolus, []),
            ["treatment lookup"] = () => Treatments().HoldsAnothersAsync(TreatmentId),
        };

        var requests = new Dictionary<string, int>();
        foreach (var (name, act) in acts)
        {
            var before = _upstream.RequestCount;
            await act();
            requests[name] = _upstream.RequestCount - before;
        }

        return requests;
    }

    [Theory]
    [MemberData(nameof(NotSyncing))]
    public async Task Nothing_goes_upstream_and_no_write_is_announced_as_ready(string state)
    {
        Store(state);

        (await RequestsPerActAsync()).Values.Should().AllBeEquivalentTo(0);
        (await Treatments().IsReadyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Turned_on_again_each_new_change_is_sent()
    {
        Store("off");
        await RequestsPerActAsync();
        Store("on");

        (await RequestsPerActAsync()).Values.Should().AllSatisfy(count => count.Should().BePositive());
        (await Treatments().IsReadyAsync()).Should().BeTrue();
    }
}
