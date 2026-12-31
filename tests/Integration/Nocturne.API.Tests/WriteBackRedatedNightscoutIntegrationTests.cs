using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>What Nightscout holds of a record it has once the record's connector reads another time or value for it.</summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    /// <summary>A type of record a connector stores, and what publishes, re-dates and corrects one.</summary>
    /// <param name="Value">The field of the document that a correction changes; null for one with no amount.</param>
    /// <param name="Redate">Null for a type of which no connector only re-dates the records.</param>
    private sealed record Reported(
        string? Value, Func<IConnectorPublisher, DateTime, double, Task<bool>> Publish,
        Func<IConnectorPublisher, DateTime, Task<bool>>? Redate, Func<IConnectorPublisher, DateTime, double, Task<bool>> Correct);

    private static Reported Of<T>(
        string? value, Func<DateTime, double, T> record, Func<IConnectorPublisher, IEnumerable<T>, Task<bool>> publish,
        Func<IConnectorPublisher, IEnumerable<T>, Task<bool>>? redate) where T : class, IV4Record =>
        new(value,
            (p, at, amount) => publish(p, [record(at, amount)]),
            redate is null ? null : (p, at) => redate(p, [record(at, 1)]),
            (p, at, amount) => p.Copied.CorrectAsync([record(at, amount)], Pump));

    private static readonly IReadOnlyDictionary<string, Reported> ReportedRecords = new Dictionary<string, Reported>
    {
        ["bolus"] = Of(
            "insulin", (at, v) => new Bolus { Timestamp = at, Insulin = v, LegacyId = "reported", SyncIdentifier = "reported", DataSource = Pump, Device = Pump },
            (p, r) => p.Treatments.PublishBolusesAsync(r, Pump, WriteOrigin.Live), (p, r) => p.Treatments.RedateBolusesAsync(r, Pump)),
        ["carbs"] = Of(
            "carbs", (at, v) => new CarbIntake { Timestamp = at, Carbs = v, LegacyId = "reported", SyncIdentifier = "reported", DataSource = Pump, Device = Pump },
            (p, r) => p.Treatments.PublishCarbIntakesAsync(r, Pump, WriteOrigin.Live), (p, r) => p.Treatments.RedateCarbIntakesAsync(r, Pump)),
        ["temp basal"] = Of(
            "absolute", (at, v) => new TempBasal
            {
                StartTimestamp = at,
                EndTimestamp = at.AddMinutes(30),
                Rate = v,
                Origin = TempBasalOrigin.Algorithm,
                LegacyId = "reported",
                SyncIdentifier = "reported",
                DataSource = Pump,
                Device = Pump,
            },
            (p, r) => p.Treatments.PublishTempBasalsAsync(r, Pump, WriteOrigin.Live), (p, r) => p.Treatments.RedateTempBasalsAsync(r, Pump)),
        ["meter reading"] = Of(
            "glucose", (at, v) => new BGCheck { Timestamp = at, Glucose = 100 + v, Units = GlucoseUnit.MgDl, LegacyId = "reported", SyncIdentifier = "reported", DataSource = Pump, Device = Pump },
            (p, r) => p.Treatments.PublishBGChecksAsync(r, Pump, WriteOrigin.Live), (p, r) => p.Treatments.RedateBGChecksAsync(r, Pump)),
        ["device event"] = Of(
            null, (at, _) => new DeviceEvent { Timestamp = at, EventType = DeviceEventType.SiteChange, LegacyId = "reported", SyncIdentifier = "reported", DataSource = Pump, Device = Pump },
            (p, r) => p.Device.PublishDeviceEventsAsync(r, Pump, WriteOrigin.Live), (p, r) => p.Device.RedateDeviceEventsAsync(r, Pump)),
        ["note"] = Of(
            null, (at, _) => new Note { Timestamp = at, Text = "reported", EventType = "Note", LegacyId = "reported", SyncIdentifier = "reported", DataSource = Pump, Device = Pump },
            (p, r) => p.Metadata.PublishNotesAsync(r, Pump, WriteOrigin.Live), redate: null),
    };

    public static IEnumerable<object[]> ARecordItsConnectorMoves_MovesInNightscout_Cases =>
        ReportedRecords.SelectMany(type => type.Value.Redate is null ? new[] { "corrected", "sent again" } : ["corrected", "sent again", "re-dated"], (type, how) => new object[] { type.Key, how });

    /// <summary>
    /// A person's edit brought the record to Nightscout. A record nobody edited stays out of it, whatever its connector does.
    /// </summary>
    [Theory]
    [MemberData(nameof(ARecordItsConnectorMoves_MovesInNightscout_Cases))]
    public async Task ARecordItsConnectorMoves_MovesInNightscout(string type, string how)
    {
        var record = ReportedRecords[type];
        var (first, second, third) = (_at.UtcDateTime, _at.UtcDateTime.AddMinutes(-10), _at.UtcDateTime.AddMinutes(-20));
        (await PublishingAsync(p => record.Publish(p, first, 2))).Should().BeTrue();
        (await ChangeAsync(second, 2)).Should().BeTrue();
        (await TreatmentsUpstreamAsync()).Should().BeEmpty("a connector's own record is not sent");
        var served = await OneServedAsync();
        served["notes"] = "edited";
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
        AtOf(await TreatmentUpstreamAsync()).Should().Be(second);

        (await ChangeAsync(third, 3)).Should().BeTrue();

        var (stored, held) = (await OneServedAsync(), await TreatmentUpstreamAsync());
        AtOf(stored).Should().Be(third);
        AtOf(held).Should().Be(third);
        ((string?)held["notes"]).Should().Be((string?)stored["notes"]);
        if (record.Value is { } value)
            Number(held, value).Should().Be(Number(stored, value)).And.Be((type == "meter reading" ? 100 : 0) + (how == "re-dated" ? 2 : 3));
        await AssertPullsBackAsEchoAsync();

        Task<bool> ChangeAsync(DateTime at, double amount) =>
            PublishingAsync(p => how switch
            {
                "corrected" => record.Correct(p, at, amount),
                "sent again" => record.Publish(p, at, amount),
                _ => record.Redate!(p, at),
            });
        static DateTime AtOf(JsonObject document) => DateTimeOffset.Parse((string)document["created_at"]!).UtcDateTime;
    }

    /// <summary>The app's document stayed for the pump's dose, which gets one of its own once its connector corrects it.</summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    public async Task ADoseCorrectedAtTheNocturneItWasCopiedFrom_IsInNightscoutOnce(string eventType)
    {
        await UploadAsync("v1 POST", RecordOf(eventType));
        await ReportFromPumpAsync(eventType);
        await TakeBackAsync("v1 POST", RecordOf(eventType, isValid: false));
        var at = _at.UtcDateTime.AddSeconds(5);

        (await PublishingAsync(p => eventType == "Correction Bolus"
            ? p.Copied.CorrectAsync([new Bolus { Timestamp = at, Insulin = 3, LegacyId = "pump-copy", DataSource = Pump, Device = Pump }], Pump)
            : p.Copied.CorrectAsync([new CarbIntake { Timestamp = at, Carbs = 40, LegacyId = "pump-copy", DataSource = Pump, Device = Pump }], Pump)))
            .Should().BeTrue();

        (await HeldAsync()).Should().Equal((await StoredAsync(Treatments)).Select(DoseOf)).And.Equal(eventType == "Correction Bolus" ? (3, 0) : (0, 40));
    }
}
