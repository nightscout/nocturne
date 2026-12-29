using System.Text.Json;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.AidConfigurations;

/// <summary>The forms AAPS 3.4 and AAPS 4.0 send, read as one.</summary>
[Trait("Category", "Unit")]
public class AapsVocabularyTests
{
    [Theory]
    [InlineData("SMB", "OpenAPSSMBPlugin")]
    [InlineData("AMA", "OpenAPSAMAPlugin")]
    [InlineData("AUTO_ISF", "OpenAPSAutoISFPlugin")]
    [InlineData("OpenAPSSMBPlugin", "OpenAPSSMBPlugin")]
    [InlineData("UNKNOWN", "UNKNOWN")]
    [InlineData(null, null)]
    public void An_algorithm_has_the_name_of_its_plugin(string? sent, string? read) =>
        AapsVocabulary.Read(new AidConfiguration { ApsPlugin = sent }).ApsPlugin.Should().Be(read);

    [Theory]
    [InlineData("0", "SensitivityAAPSPlugin")]
    [InlineData("1", "SensitivityWeightedAveragePlugin")]
    [InlineData("2", "SensitivityOref1Plugin")]
    [InlineData("SensitivityOref1Plugin", "SensitivityOref1Plugin")]
    [InlineData("-1", "-1")]
    public void A_sensitivity_number_has_the_name_of_its_plugin(string sent, string read) =>
        AapsVocabulary.Read(new AidConfiguration { SensitivityPlugin = sent }).SensitivityPlugin.Should().Be(read);

    [Theory]
    [InlineData("2", "InsulinOrefRapidActingPlugin")]
    [InlineData("3", "InsulinOrefUltraRapidActingPlugin")]
    [InlineData("4", "InsulinOrefFreePeakPlugin")]
    [InlineData("5", "InsulinLyumjevPlugin")]
    [InlineData("1", "1")]
    public void An_insulin_number_has_the_name_of_its_plugin(string sent, string read) =>
        AapsVocabulary.Read(new AidConfiguration { InsulinPlugin = sent }).InsulinPlugin.Should().Be(read);

    [Theory]
    [InlineData("use_smb", "\"true\"", "true")]
    [InlineData("use_smb", "\"false\"", "false")]
    [InlineData("openapsmb_max_iob", "\"-7.5\"", "-7.5")]
    [InlineData("pp_ISF_weight", "\"1.0E-4\"", "0.0001")]
    [InlineData("openapsmb_max_iob", "7.5", "7.5")]
    [InlineData("age", "\"adult\"", "\"adult\"")]
    [InlineData("lgsThreshold", "\"65.0\"", "65.0")]
    [InlineData("lgsThreshold", "36", "36")]
    [InlineData("lgsThreshold", "\"4.0\"", "72.07280")]
    [InlineData("lgsThreshold", "\"-70000000000000000000000000000\"", "-70000000000000000000000000000")]
    [InlineData("openapsama_smb_delivery_ratio_bg_range", "\"10.0\"", "10.0")]
    [InlineData("openapsama_smb_delivery_ratio_bg_range", "\"2.0\"", "36.03640")]
    [InlineData("openapsama_smb_delivery_ratio_bg_range", "\"0.0\"", "0.0")]
    public void A_setting_is_the_value_its_text_stands_for_with_glucose_in_mg_dL(string name, string sent, string read)
    {
        var settings = AapsVocabulary.Read(new AidConfiguration
        {
            Settings = new Dictionary<string, JsonElement> { [name] = JsonSerializer.Deserialize<JsonElement>(sent) },
        }).Settings;

        var value = settings.Should().ContainSingle().Which.Value;
        JsonElement.DeepEquals(value, JsonSerializer.Deserialize<JsonElement>(read)).Should().BeTrue($"{value.GetRawText()} is to be {read}");
    }
}
