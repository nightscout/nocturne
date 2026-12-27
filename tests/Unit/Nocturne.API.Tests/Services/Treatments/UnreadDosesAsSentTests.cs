using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Legacy;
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
