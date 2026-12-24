using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ApsStoredColumnsTargetTests
{
    private static double? TargetOf(string command) =>
        ApsStoredColumns.TargetMgdl(JsonSerializer.Deserialize<OpenApsSuggested>(command));

    [Theory]
    [InlineData("""{"targetBG":100,"current_target":110,"target_bg":120}""", 100.0)]
    [InlineData("""{"current_target":110,"target_bg":120}""", 110.0)]
    [InlineData("""{"target_bg":120}""", 120.0)]
    public void The_first_key_sent_gives_the_target(string command, double expected)
    {
        TargetOf(command).Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"targetBG":null,"current_target":110}""", 110.0)]
    [InlineData("""{"targetBG":0,"current_target":110}""", 110.0)]
    [InlineData("""{"current_target":null,"target_bg":120}""", 120.0)]
    [InlineData("""{"current_target":"110","target_bg":120}""", 120.0)]
    [InlineData("""{"current_target":-1,"target_bg":120}""", 120.0)]
    [InlineData("""{"current_target":1e999,"target_bg":120}""", 120.0)]
    public void A_key_that_holds_no_positive_number_is_passed_over(string command, double expected)
    {
        TargetOf(command).Should().Be(expected);
    }

    [Theory]
    [InlineData("targetBG")]
    [InlineData("current_target")]
    [InlineData("target_bg")]
    public void A_target_below_the_ceiling_is_mmol_and_one_at_it_is_mgdl(string key)
    {
        TargetOf($$"""{"{{key}}":5.6}""").Should().Be(5.6 * GlucoseConstants.MgdlPerMmol);
        TargetOf($$"""{"{{key}}":29.9}""").Should().Be(29.9 * GlucoseConstants.MgdlPerMmol);
        TargetOf($$"""{"{{key}}":30}""").Should().Be(30);
    }

    [Fact]
    public void No_command_and_a_command_without_a_target_have_none()
    {
        ApsStoredColumns.TargetMgdl(null).Should().BeNull();
        TargetOf("""{"bg":120,"eventualBG":95}""").Should().BeNull();
    }
}
