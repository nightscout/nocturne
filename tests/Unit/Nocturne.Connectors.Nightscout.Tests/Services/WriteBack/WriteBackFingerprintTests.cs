using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// <see cref="WriteBackFingerprint"/> of a document as write-back sends it and of the copy Nightscout
/// serves back, both read as the connector's pull reads them. An unchanged copy must match what was
/// sent, or every pull would apply it as an edit and send it back again.
/// </summary>
[Trait("Category", "Unit")]
public class WriteBackFingerprintTests
{
    private static string Pulled(string json) =>
        WriteBackFingerprint.Of(JsonSerializer.Deserialize<Treatment>(json, UpstreamIdentityJson.ReadOptions)!);

    private static Treatment Bolus(double insulin = 1.5) => new()
    {
        Id = "66f0a1b2c3d4e0f6a7b8c9d0",
        LegacyId = "66f0a1b2c3d4e0f6a7b8c9d0",
        EventType = "Meal Bolus",
        Insulin = insulin,
        Carbs = 30,
        Notes = "lunch",
        EnteredBy = "nocturne",
        CreatedAt = "2026-09-01T08:00:00Z",
        DataSource = "aaps",
    };

    [Fact]
    public void TheCopyNightscoutStores_MatchesWhatWasSent()
    {
        var sent = NightscoutTreatmentWriteBackSink.AsPulled(Bolus());

        Pulled("""
            {
              "srvModified": 1788249600123, "utcOffset": 0, "notes": "lunch", "carbs": 30.0,
              "_id": "66f0a1b2c3d4e0f6a7b8c9d1", "identifier": "66f0a1b2c3d4e0f6a7b8c9d0",
              "created_at": "2026-09-01T08:00:00.000Z", "insulin": 1.50, "eventType": "Meal Bolus",
              "enteredBy": "nocturne", "srvCreated": 1788249600123, "glucose": null, "protein": 0, "duration": 0
            }
            """).Should().Be(sent);
    }

    [Fact]
    public void TheTimestampCountsByInstantNotByFormat() =>
        Pulled("""{"eventType":"Note","notes":"x","created_at":"2026-09-01T10:00:00+02:00"}""")
            .Should().Be(Pulled("""{"eventType":"Note","notes":"x","created_at":"2026-09-01T08:00:00.000Z"}"""));

    [Theory]
    [InlineData("""{"eventType":"Meal Bolus","insulin":2.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z"}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":45,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z"}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:05:00.000Z"}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"dinner","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z"}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z","isValid":false}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z","type":"SMB"}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z","automatic":true}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z","insulinDelivered":1.2}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z","insulinProgrammed":1.6}""")]
    public void AnEditMadeUpstream_DiffersFromWhatWasSent(string edited) =>
        Pulled(edited).Should().NotBe(NightscoutTreatmentWriteBackSink.AsPulled(Bolus()));

    [Fact]
    public void AValidFlag_CountsOnlyWhenFalse() =>
        Pulled("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z","isValid":true}""")
            .Should().Be(NightscoutTreatmentWriteBackSink.AsPulled(Bolus()));

    [Fact]
    public void AnAutomaticFlag_CountsOnlyWhenTrue() =>
        Pulled("""{"eventType":"Meal Bolus","insulin":1.5,"carbs":30,"notes":"lunch","enteredBy":"nocturne","created_at":"2026-09-01T08:00:00.000Z","automatic":false}""")
            .Should().Be(NightscoutTreatmentWriteBackSink.AsPulled(Bolus()));

    [Fact]
    public void ThePreBolusWriteBackLeavesOut_IsNotFingerprinted()
    {
        var meal = Bolus();
        meal.PreBolus = 15;

        NightscoutTreatmentWriteBackSink.AsPulled(meal).Should().Be(NightscoutTreatmentWriteBackSink.AsPulled(Bolus()));
    }

    [Fact]
    public void OnlyTheDocumentUpstreamAcceptedLast_IsTheLastSend()
    {
        var now = DateTimeOffset.UnixEpoch.AddYears(50);
        var accepted = WriteBackFingerprint.Accepted(null, ["a"], now);

        WriteBackFingerprint.IsLastSend(accepted, "a").Should().BeTrue();
        WriteBackFingerprint.IsLastSend(accepted, "b").Should().BeFalse();
        WriteBackFingerprint.IsLastSend(WriteBackFingerprint.Sending(accepted, ["b"], now), "a").Should().BeFalse("upstream may hold the other");
        WriteBackFingerprint.IsLastSend(WriteBackFingerprint.Applied(accepted, ["c"], now, recordAccepted: true), "a").Should().BeFalse();
        WriteBackFingerprint.IsLastSend(WriteBackFingerprint.Removed(accepted, now), "a").Should().BeFalse();
        WriteBackFingerprint.IsLastSend(null, "a").Should().BeFalse();
    }
}
