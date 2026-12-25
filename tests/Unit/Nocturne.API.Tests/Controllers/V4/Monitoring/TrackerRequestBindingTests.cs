using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Controllers.V4.Monitoring;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>A body that leaves out a value a tracker write needs is refused, not read as the value's default.</summary>
[Trait("Category", "Unit")]
public class TrackerRequestBindingTests
{
    private static readonly JsonSerializerOptions Wire =
        new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Theory]
    [InlineData(typeof(CompleteTrackerInstanceRequest), """{"completionNotes":"x"}""", """{"reason":"Failed"}""")]
    [InlineData(typeof(CompleteTrackerInstanceRequest), """{"reason":null}""", """{"reason":"Completed"}""")]
    [InlineData(typeof(ReplacedRunRequest), """{"reason":"Failed"}""", """{"reason":"Failed","instanceId":"5b31c6b2-5aeb-5965-8171-c52706e19e9b"}""")]
    [InlineData(typeof(StartTrackerInstanceRequest), "{}", """{"definitionId":"5b31c6b2-5aeb-5965-8171-c52706e19e9b"}""")]
    [InlineData(typeof(CorrectTrackerInstanceRequest), "{}", """{"definitionId":"5b31c6b2-5aeb-5965-8171-c52706e19e9b"}""")]
    [InlineData(typeof(CreateTrackerPresetRequest), """{"name":"x"}""", """{"definitionId":"5b31c6b2-5aeb-5965-8171-c52706e19e9b"}""")]
    public void A_body_without_the_value_is_refused(Type request, string without, string with)
    {
        FluentActions.Invoking(() => JsonSerializer.Deserialize(without, request, Wire)).Should().Throw<JsonException>();
        FluentActions.Invoking(() => JsonSerializer.Deserialize(with, request, Wire)).Should().NotThrow();
    }
}
