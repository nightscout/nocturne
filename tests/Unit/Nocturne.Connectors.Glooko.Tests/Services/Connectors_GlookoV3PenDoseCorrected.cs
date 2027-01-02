// Target test project: tests/Unit/Nocturne.Connectors.Glooko.Tests (place in Services/)
using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A pen dose that a person corrects in Glooko is one dose, also in V3 mode.</summary>
[Trait("Category", "Unit")]
public class Connectors_GlookoV3PenDoseCorrectedTests
{
    private static readonly DateTime Now = new(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);

    private readonly StoringConnectorPublisher _store = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));

    private async Task SyncAsync(double units)
    {
        var amount = units.ToString(CultureInfo.InvariantCulture);
        var handler = new GlookoEndpointHandler(
            v3PenAmounts: $"\"y\":{amount},\"value\":{amount}", withEveryBolusSeries: true, hoursIntoWindow: 48);
        var service = new RecordingGlookoConnectorService(
            new HttpClient(handler), new StaticGlookoTokenProvider(_clock), rejected: null, _store, clock: _clock);
        var result = await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.BasalInjections], From = Now.AddDays(-3) },
            GlookoSyncHarness.Config(useV3Api: true), CancellationToken.None);
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task Audit_APenDoseWithACorrectedAmount_IsStoredOnce()
    {
        await SyncAsync(10);
        _store.Stored.Values.OfType<Bolus>().Select(b => b.Insulin).Should().Equal(10);
        _store.Stored.Values.OfType<BasalInjection>().Select(b => b.Units).Should().Equal(10);

        await SyncAsync(8);

        _store.Stored.Values.OfType<BasalInjection>().Select(b => b.Units).Should().Equal(8);
        _store.Stored.Values.OfType<Bolus>().Select(b => b.Insulin).Should().Equal(8);
    }
}
