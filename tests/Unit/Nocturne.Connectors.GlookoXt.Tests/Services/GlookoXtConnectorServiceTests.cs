using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Connectors.GlookoXt.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.GlookoXt.Tests.Services;

public class GlookoXtConnectorServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly FakeGlookoXtDataClient _source = new() { Account = new GlookoXtAccount { BloodGlucoseUnit = "mg/dl" } };
    private readonly StoringConnectorPublisher _store = new();
    private readonly ConnectorTokenCache _tokens;

    public GlookoXtConnectorServiceTests() => _tokens = new ConnectorTokenCache(_clock);

    private string TokenFor(TimeSpan life) => GlookoXtJwtTests.Token((_clock.GetUtcNow() + life).ToUnixTimeSeconds());

    private GlookoXtRecord At(TimeSpan ago, long id, Action<GlookoXtRecord> set)
    {
        var record = new GlookoXtRecord { Id = id, RecordedAt = (_clock.GetUtcNow() - ago).ToString("O") };
        set(record);
        return record;
    }

    private Task<SyncResult> SyncAsync(string? token = "", SyncRequest? request = null)
    {
        var resolver = new ConnectorServerResolver<GlookoXtConnectorConfiguration>(null, null, null);
        var tokens = new GlookoXtAuthTokenProvider(
            new HttpClient(), _tokens, resolver, ResolvedTenant.Accessor(), NullLogger<GlookoXtAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), _clock);
        var service = new GlookoXtConnectorService(
            new HttpClient(), resolver, NullLogger<GlookoXtConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            tokens, _source, _clock, _store);
        var config = new GlookoXtConnectorConfiguration
        {
            Enabled = true, Email = "patient@example.com",
            AccessToken = token == "" ? TokenFor(TimeSpan.FromDays(300)) : token,
        };
        return service.SyncDataAsync(request ?? new SyncRequest(), config, CancellationToken.None);
    }

    private TimeSpan ReadBack() => _clock.GetUtcNow().UtcDateTime - _source.Windows.Min(w => w.From);

    [Fact]
    public async Task WithoutAToken_OrWithAnExpiredOne_ThePersonMustSignIn_AndGlookoXtIsNotAsked()
    {
        foreach (var token in new[] { null, TokenFor(TimeSpan.FromDays(-1)) })
        {
            var result = await SyncAsync(token);

            result.Success.Should().BeFalse();
            result.Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
        }

        _source.Connections.Should().Be(0);
    }

    [Theory]
    [InlineData(ConnectorSyncReason.SignInReconnectRequired)]
    [InlineData(ConnectorSyncReason.SignInUnavailable)]
    public async Task ASessionThatDoesNotOpen_FailsWithItsOwnReason_AndStoresNothing(ConnectorSyncReason reason)
    {
        _source.ConnectFailure = new GlookoXtSessionException(reason, "no session");

        var result = await SyncAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(reason);
        _store.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task ASync_StoresEachTypeOfARecord_FromOneSession_AndNamesTheEndOfTheSignIn()
    {
        _source.Records =
        [
            At(TimeSpan.FromHours(3), 1, r => r.GlycemiaCgm = 120),
            At(TimeSpan.FromHours(3), 2, r => { r.FastInsulin = 2.5; r.Carbs = 30; }),
        ];

        var result = await SyncAsync(TokenFor(TimeSpan.FromDays(5)));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        result.SignInExpiresAt.Should().Be(Start.UtcDateTime.AddDays(5));
        _source.Connections.Should().Be(1);
        _store.Stored.Keys.Should().BeEquivalentTo(
        [
            (nameof(SensorGlucose), "glookoxt_1_cgm"), (nameof(Bolus), "glookoxt_2_fast"), (nameof(CarbIntake), "glookoxt_2_carbs"),
        ]);
    }

    [Fact]
    public async Task LowFingersticksInAnUnknownUnit_AreNotStored()
    {
        _source.Account = null;
        _source.Records = [At(TimeSpan.FromHours(3), 1, r => r.Glycemia = 20)];

        var result = await SyncAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        _store.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task TheFirstRunReadsTheHistory_LaterOnesADay_AndOneADayTwoWeeks()
    {
        await SyncAsync();
        ReadBack().Should().BeGreaterThan(TimeSpan.FromDays(150));

        _source.Windows.Clear();
        _clock.Advance(TimeSpan.FromMinutes(15));
        await SyncAsync();
        ReadBack().Should().Be(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(15));

        _source.Windows.Clear();
        _clock.Advance(TimeSpan.FromDays(1));
        await SyncAsync();
        ReadBack().Should().Be(TimeSpan.FromDays(14));
    }

    [Fact]
    public async Task ARunThatFailed_LeavesItsTimeToTheNextRun()
    {
        await SyncAsync();
        _source.ReadFailure = new TimeoutException("no answer");
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromDays(10));
            (await SyncAsync()).Success.Should().BeFalse();
        }

        _source.ReadFailure = null;
        _source.Windows.Clear();
        await SyncAsync();

        ReadBack().Should().Be(TimeSpan.FromDays(31));
    }

    /// <summary>A publish skips a stored rate, so its end arrives only by moving the stored row.</summary>
    [Fact]
    public async Task ARateThatWasNewestAtTheLastRun_GetsItsEndFromTheNextChange()
    {
        _source.Records = [At(TimeSpan.FromHours(2), 1, r => r.BasalRate = 0.8)];
        await SyncAsync();
        var open = _store.Stored.Values.OfType<TempBasal>().Single();
        open.EndTimestamp.Should().BeNull();

        _source.Records.Add(At(TimeSpan.FromHours(1), 2, r => r.BasalRate = 0));
        await SyncAsync();

        _store.Redated[nameof(TempBasal)].Cast<TempBasal>().Should().ContainSingle(t => t.LegacyId == open.LegacyId)
            .Which.EndTimestamp.Should().Be(open.StartTimestamp.AddHours(1));
    }
}
