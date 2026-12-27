using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

[Trait("Category", "Unit")]
public class UnreadDosesAsSentTests
{
    [Fact]
    public void A_refused_dose_is_named_in_the_log_and_its_value_is_not()
    {
        var log = new Mock<ILogger>();
        log.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var treatment = NightscoutUploadBody.ReadObject<Treatment>(
            JsonDocument.Parse("""{"eventType":"Meal Bolus","insulin":"2,5U","carbs":20}""").RootElement)!;

        TreatmentRefusal.StoredInPart(log.Object, 0, treatment).Reason.Should().NotContain("2,5U");
        TreatmentRefusal.Reject(log.Object, 0, treatment, new JsonException("The dose is not a number.")).Reason.Should().NotContain("2,5U");

        var lines = log.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log))
            .Select(i => $"{i.Arguments[2]} {i.Arguments[3]}").ToList();
        lines.Should().HaveCount(2).And.NotContain(line => line.Contains("2,5U"));
    }

    /// <summary>What v3 or the socket refused is told as v1 tells it, and only what lost a dose is.</summary>
    [Fact]
    public void An_unread_body_names_the_treatments_that_lose_a_dose_and_logs_no_value()
    {
        var log = new Mock<ILogger>();
        log.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

        var refused = Unread("""
            [{"identifier":"a","eventType":"Meal Bolus","insulin":"2,5U","carbs":"20 g"},
             {"eventType":"Meal Bolus","insulin":2},
             {"identifier":"b","insulin":"2,5U","isValid":false},
             {"eventType":"Temp Basal","rate":"fast","percent":"2,5U","durationInMilliseconds":{}},
             {"eventType":"Exercise","duration":"2,5U"},
             {"identifier":"c","insulin":"abc","insulin":2},
             null, 5, "2,5U", ["2,5U"]]
            """);

        refused.Select(r => (r.Record.Id, r.Reason)).Should().Equal(
            ("a", "Nocturne could not read the insulin and carbs as a number and refused the upload; nothing of it is stored"),
            (null, "Nocturne could not read the basal rate and duration as a number and refused the upload; nothing of it is stored"),
            ("c", "Nocturne could not read the insulin as a number and refused the upload; nothing of it is stored"));
        Unread("\"2,5U\"").Should().BeEmpty();
        Unread($"[{string.Join(",", Enumerable.Repeat("""{"insulin":"2,5U"}""", 1001))}]").Should().BeEmpty("it is refused for its length");
        Unread("""{"_id":"body","insulin":"2,5U"}""", "path").Should().ContainSingle().Which.Record.Id.Should().Be("path");

        var stored = new Treatment { Id = "c", EventType = "Correction Bolus", Insulin = 2 };
        var change = Change("""{"insulin":"2,5U","notes":"n"}""")!;
        (change.Record.Id, change.Record.Insulin, change.Record.Notes, change.Reason).Should().Be(
            ("c", 2, null, "Nocturne could not read the insulin as a number and refused the change; the stored treatment is as it was"));
        change.Record.UnreadDosesAsSent!.Keys.Should().Equal("insulin");
        stored.UnreadDosesAsSent.Should().BeNull();
        change.Change.Should().Be("insulin");
        Change("""{"insulin":"2.5"}""").Should().NotBeNull("a patch reads no number that is text");
        Change("""{"insulin":3,"notes":"2,5U"}""").Should().BeNull();
        Change("""{"insulin":"2,5U","amount":2}""").Should().NotBeNull("nothing of a refused change is stored");
        Change("""{"insulin":"\ud800"}""").Should().NotBeNull();
        Unread("""{"eventType":"Temp Basal","insulin":"2,5U","rate":1.2,"duration":30}""").Should().ContainSingle();
        Unread("""{"eventType":"Temp Basal","absolute":"2,5U","rate":1.2,"duration":30}""").Should().ContainSingle();
        Change("[]").Should().BeNull();

        var lines = log.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log))
            .Select(i => $"{i.Arguments[2]} {i.Arguments[3]}").ToList();
        lines.Should().NotBeEmpty().And.NotContain(line => line.Contains("2,5U"));

        IReadOnlyList<BulkWriteRejection<Treatment>> Unread(string json, string? id = null) =>
            TreatmentRefusal.Unread(log.Object, Json(json), NightscoutJsonBody.Options, id);
        BulkWriteRejection<Treatment>? Change(string json) =>
            TreatmentRefusal.UnreadChange(log.Object, stored, Json(json), JsonSerializerOptions.Default);
    }

    /// <summary>A change to a stored treatment loses what it sent and no other field of it gives.</summary>
    [Theory]
    [InlineData("Temp Basal", """{"duration":"45 min"}""", "duration")]
    [InlineData("Temp Basal", """{"durationInMilliseconds":"abc"}""", "duration")]
    [InlineData("Temp Basal", """{"duration":"abc","durationInMilliseconds":60000}""", "")]
    [InlineData("Temp Basal", """{"rate":"abc","duration":45}""", "basal rate")]
    [InlineData("Temp Basal", """{"rate":"abc","absolute":1}""", "")]
    [InlineData("Temp Basal", """{"insulin":"abc","rate":1}""", "")]
    [InlineData("Temp Basal", """{"insulin":"abc"}""", "insulin")]
    [InlineData("Meal Bolus", """{"insulin":"abc","carbs":"abc"}""", "insulin,carbs")]
    [InlineData("Meal Bolus", """{"insulin":"abc","insulin":2}""", "")]
    [InlineData("Exercise", """{"duration":"45 min","rate":"abc"}""", "")]
    [InlineData("Temp Basal", """{"notes":"abc","duration":45}""", "")]
    public void A_change_loses_the_doses_it_sent_and_no_other_field_gives(string eventType, string change, string lost)
    {
        var stored = new Treatment { EventType = eventType, Absolute = 1.5, DurationInMilliseconds = 1_800_000, UnreadDoses = UnreadDoses.Carbs };

        UnreadDoseFields.KeepSent(stored, JsonDocument.Parse(change).RootElement);

        string.Join(",", UnreadDoseFields.LostOfSent(stored)).Should().Be(lost);
    }

    [Fact]
    public void A_patch_keeps_the_length_it_sent()
    {
        var stored = new Treatment { Id = "t-1", EventType = "Temp Basal", Mills = 1_790_000_000_000, Absolute = 0.8, Duration = 30 };

        TreatmentService.ApplyJsonPatch(
            stored, JsonDocument.Parse("""{"duration":"45 min"}""").RootElement, Mock.Of<IDocumentProcessingService>());

        stored.UnreadDosesAsSent.Should().ContainKey("duration").WhoseValue.GetString().Should().Be("45 min");
        stored.Duration.Should().Be(30);
    }
}
