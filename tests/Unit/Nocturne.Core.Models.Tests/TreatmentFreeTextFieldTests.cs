using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// A free-text treatment field takes the string form of a number or a boolean, as Nightscout
/// stores what it is given, rather than refusing the document.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentFreeTextFieldTests
{
    [Fact]
    public void Number_And_Boolean_In_Free_Text_Fields_Read_As_Their_String_Form()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Note","notes":5,"reason":true,"reasonDisplay":false,"glucoseType":1.5,"enteredBy":7}"""
        )!;

        treatment.Notes.Should().Be("5");
        treatment.Reason.Should().Be("true");
        treatment.ReasonDisplay.Should().Be("false");
        treatment.GlucoseType.Should().Be("1.5");
        treatment.EnteredBy.Should().Be("7");
    }

    [Fact]
    public void Number_As_EventType_Reads_As_Its_String_Form()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>("""{"eventType":12}""")!;

        treatment.EventType.Should().Be("12");
    }

    [Fact]
    public void String_In_Free_Text_Fields_Is_Unchanged()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"notes":"5","reason":"true"}"""
        )!;

        treatment.Notes.Should().Be("5");
        treatment.Reason.Should().Be("true");
    }

    [Fact]
    public void Free_Text_Fields_Serialize_As_Strings()
    {
        var json = JsonSerializer.Serialize(
            JsonSerializer.Deserialize<Treatment>("""{"notes":5,"reason":true}""")!
        );
        var root = JsonSerializer.Deserialize<JsonElement>(json);

        root.GetProperty("notes").GetString().Should().Be("5");
        root.GetProperty("reason").GetString().Should().Be("true");
    }
}
