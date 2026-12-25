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
using Nocturne.Core.Models;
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

    private Task<SyncResult> SyncAsync(
        string? token = "", SyncRequest? request = null, bool stateSpans = true,
        string email = "patient@example.com")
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
            Enabled = true,
            Email = email,
            SyncStateSpans = stateSpans,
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
    public async Task AnAccountUnitThatTheValuesProveWrong_HoldsBackTheGlucose_AndNoDose()
    {
        _source.Account = new GlookoXtAccount { BloodGlucoseUnit = "mmol/l" };
        _source.Records =
        [
            At(TimeSpan.FromHours(3), 1, r => r.GlycemiaCgm = 120), At(TimeSpan.FromHours(3), 2, r => r.FastInsulin = 2.5),
        ];

        var result = await SyncAsync();

        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        _store.Stored.Keys.Should().Equal((nameof(Bolus), "glookoxt_2_fast"));
    }

    [Fact]
    public async Task TheHistoryIsReadInWeeks_NewestFirst_AndEachTimeOnce()
    {
        (await SyncAsync()).Success.Should().BeTrue();

        ReadBack().Should().BeGreaterThan(TimeSpan.FromDays(150));
        _source.Windows.Should().OnlyContain(w => w.To - w.From <= TimeSpan.FromDays(7));
        _source.Windows.Skip(1).Select(w => w.To).Should().Equal(_source.Windows.SkipLast(1).Select(w => w.From));
        _source.Connections.Should().Be(1);
    }

    [Fact]
    public async Task ALaterRunReadsADay_AndOneADayTwoWeeks()
    {
        await SyncAsync();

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
    public async Task ARunThatFailedAtOnce_LeavesItsTimeToTheNextRun()
    {
        await SyncAsync();
        _source.OnRead = (_, _) => throw new TimeoutException("no answer");
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromDays(10));
            (await SyncAsync()).Success.Should().BeFalse();
        }

        _source.OnRead = null;
        _source.Windows.Clear();
        await SyncAsync();

        ReadBack().Should().Be(TimeSpan.FromDays(31));
    }

    [Fact]
    public async Task ARunThatFailsInTheHistory_KeepsWhatItStored_AndTheNextGoesOnBelowIt()
    {
        _source.Records = [At(TimeSpan.FromHours(3), 1, r => r.Carbs = 10)];
        _source.OnRead = (_, _) =>
        {
            if (_source.Windows.Count == 4) throw new TimeoutException("no answer");
        };

        (await SyncAsync()).Success.Should().BeFalse();
        _store.Stored.Should().ContainSingle();
        var failed = _source.Windows[3];

        _source.OnRead = null;
        _source.Windows.Clear();
        _clock.Advance(TimeSpan.FromMinutes(15));
        (await SyncAsync()).Success.Should().BeTrue();

        _source.Windows[0].From.Should().Be(Start.UtcDateTime.AddDays(-1));
        _source.Windows[1].To.Should().Be(failed.To, "what lies between is stored");
    }

    [Fact]
    public async Task ARunThatHasUsedItsTime_StopsInTheHistory_AndNotInTheNewPart()
    {
        // Each window takes a minute, and a run has a minute and a half for the history.
        _source.OnRead = (_, _) => _clock.Advance(TimeSpan.FromMinutes(1));
        await SyncAsync();
        _source.Windows.Should().HaveCount(2);
        var stoppedAt = _source.Windows[^1].From;

        _source.Windows.Clear();
        _clock.Advance(TimeSpan.FromDays(1));
        await SyncAsync();

        ReadBack().Should().BeCloseTo(TimeSpan.FromDays(14), TimeSpan.FromMinutes(5), "the new part is read whole");

        _source.Windows.Clear();
        await SyncAsync();
        _source.Windows[1].To.Should().Be(stoppedAt, "what the runs before stored is not read again");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherAccount_OrATypeThatWasNotRead_HasItsWholeHistoryToRead(bool otherAccount)
    {
        await SyncAsync(stateSpans: otherAccount);
        _source.Windows.Clear();

        await SyncAsync(email: otherAccount ? "another@example.com" : "patient@example.com");

        ReadBack().Should().BeGreaterThan(TimeSpan.FromDays(150));
    }

    [Fact]
    public async Task ARangeThatWasAskedFor_IsReadAlone_AndMovesNoPosition()
    {
        var to = Start.UtcDateTime.AddDays(-30);
        await SyncAsync(request: new SyncRequest { From = to.AddDays(-10), To = to });

        _source.Windows.Should().HaveCount(2);
        _source.Windows.Max(w => w.To).Should().Be(to);
        _source.Windows.Clear();
        await SyncAsync();
        ReadBack().Should().BeGreaterThan(TimeSpan.FromDays(150));
    }

    [Fact]
    public async Task ADoseAtTheBorderOfTwoSteps_IsStoredOnce()
    {
        _source.Records = [At(TimeSpan.FromDays(7) - TimeSpan.FromHours(1), 1, r => r.FastInsulin = 2)];

        var result = await SyncAsync();

        result.ItemsSynced[SyncDataType.Boluses].Should().Be(1);
    }

    /// <summary>What makes an export or the unit of one week fail can last, and the doses before it must still arrive.</summary>
    [Fact]
    public async Task AnExportThatFails_HoldsBackNoDoseOfTheHistory_AndIsReadAgainADayLater()
    {
        _source.Records = [At(TimeSpan.FromHours(3), 1, r => r.FastInsulin = 2), At(TimeSpan.FromDays(100), 2, r => r.FastInsulin = 3)];
        _source.ExportFailure = new InvalidDataException("no zone");

        (await SyncAsync()).Success.Should().BeFalse();
        _store.Stored.Keys.Should().BeEquivalentTo([(nameof(Bolus), "glookoxt_1_fast"), (nameof(Bolus), "glookoxt_2_fast")]);

        _source.ExportFailure = null;
        _source.Windows.Clear();
        _clock.Advance(TimeSpan.FromMinutes(15));
        (await SyncAsync()).Success.Should().BeTrue();
        _source.Windows.Should().ContainSingle();

        _clock.Advance(TimeSpan.FromDays(1));
        await SyncAsync();
        ReadBack().Should().BeGreaterThan(TimeSpan.FromDays(150));

        _source.Windows.Clear();
        _clock.Advance(TimeSpan.FromDays(1));
        await SyncAsync();
        ReadBack().Should().Be(TimeSpan.FromDays(14), "nothing is left to read again");
    }

    [Fact]
    public async Task AStoreThatDoesNotTakeAStep_LeavesTheRestToTheNextRun()
    {
        _source.Records = [At(TimeSpan.FromHours(3), 1, r => { r.BasalRate = 1; r.Duration = 30; })];
        _store.FailRedates = true;

        (await SyncAsync()).Success.Should().BeFalse();

        _source.Windows.Should().ContainSingle();
    }

    /// <summary>Boost ends some days after the step in which the loop started.</summary>
    [Fact]
    public async Task AModeOfManyDays_IsCutByABoostOfALaterStep()
    {
        var loop = Start.UtcDateTime.AddDays(-7);
        var boost = loop.AddDays(4);
        _source.Export = new GlookoXtExport
        {
            Rows =
            [
                new() { TimestampUtc = loop, DurationMs = (long)TimeSpan.FromDays(6).TotalMilliseconds, Event = "pumpMode - Closed loop" },
                new() { TimestampUtc = boost, DurationMs = 3_600_000, Event = "pumpSettingsOverride - boost" },
            ],
        };

        await SyncAsync();

        _store.Stored.Values.OfType<StateSpan>().OrderBy(s => s.StartTimestamp)
            .Select(s => (s.State, s.StartTimestamp, s.EndTimestamp)).Should().Equal(
                ("Automatic", loop, boost), ("Boost", boost, boost.AddHours(1)), ("Automatic", boost.AddHours(1), loop.AddDays(6)));
    }

    [Fact]
    public async Task ARateBelowTheStepWhereARunStopped_EndsAtTheStoredOneAboveIt()
    {
        var border = Start.UtcDateTime + GlookoXtConstants.FutureSlack - TimeSpan.FromDays(7);
        _source.Records =
        [
            At(Start.UtcDateTime - border + TimeSpan.FromHours(1), 1, r => r.BasalRate = 0.8),
            At(Start.UtcDateTime - border - TimeSpan.FromHours(1), 2, r => r.BasalRate = 0.5),
        ];
        _source.OnRead = (_, _) => _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        _source.Windows.Should().ContainSingle();

        _source.OnRead = null;
        await SyncAsync();

        _store.Stored.Values.OfType<TempBasal>().Single(t => t.LegacyId == "glookoxt_1_basal").EndTimestamp
            .Should().Be(border + TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task ARunThatWantsNothingFromTheExport_DoesNotAskForIt()
    {
        await SyncAsync(request: new SyncRequest
        {
            From = Start.UtcDateTime.AddDays(-1),
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses],
        });

        _source.ExportWindows.Should().BeEmpty();
    }

    /// <summary>A row that no longer covers any time must not lie over the mode that took its place.</summary>
    [Fact]
    public async Task AModeThatALaterBoostCovers_LosesItsTime_AndOneThatWasNeverStoredIsNotWritten()
    {
        var at = Start.UtcDateTime.AddHours(-5);
        GlookoXtExportRow Row(string name, int minutes) => new() { TimestampUtc = at, DurationMs = minutes * 60_000L, Event = name };
        _source.Export = new GlookoXtExport { Rows = [Row("pumpMode - Closed loop", 30)] };
        await SyncAsync();
        var automatic = _store.Stored.Values.OfType<StateSpan>().Single();

        _source.Export = new GlookoXtExport
        {
            Rows = [.. _source.Export.Rows, Row("pumpSettingsOverride - boost", 60), Row("pumpSettingsOverride - easeOff", 10)],
        };
        await SyncAsync();

        var stored = _store.Stored.Values.OfType<StateSpan>().ToList();
        stored.Should().HaveCount(3);
        stored.Single(s => s.OriginalId == automatic.OriginalId).EndTimestamp.Should().Be(at);
    }

    [Theory]
    [InlineData("yesterday", false)]
    [InlineData(null, true)]
    public async Task ABasalReadWithARecordThatDoesNotRead_DeletesNoStoredRate(string? unreadableTime, bool reconciles)
    {
        _source.Records = [At(TimeSpan.FromHours(2), 1, r => r.BasalRate = 0.8)];
        if (unreadableTime is not null)
            _source.Unreadable = [new GlookoXtRecord { Id = 2, RecordedAt = unreadableTime }];

        await SyncAsync(request: new SyncRequest { From = Start.UtcDateTime.AddDays(-1) });

        _store.TempBasalPublishes.Should().ContainSingle().Which.Reconcile.Should().Be(reconciles);
    }

    [Fact]
    public async Task TheLastRateOfAStep_EndsAtTheFirstOneOfTheNextStep()
    {
        var border = TimeSpan.FromDays(7) - GlookoXtConstants.FutureSlack;
        _source.Records =
        [
            At(border + TimeSpan.FromHours(1), 1, r => r.BasalRate = 0.8), At(border - TimeSpan.FromHours(1), 2, r => r.BasalRate = 0.5),
        ];

        await SyncAsync();

        _store.Stored.Values.OfType<TempBasal>().OrderBy(t => t.StartTimestamp).First().EndTimestamp
            .Should().Be(Start.UtcDateTime - border + TimeSpan.FromHours(1));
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
