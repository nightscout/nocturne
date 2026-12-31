using System.Text.Json;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.AidConfigurations;

/// <summary>What the two uploads of AAPS say it runs: the device status of 3.4 and the settings document of 4.0.</summary>
[Trait("Category", "Unit")]
public class AapsConfigurationReaderTests
{
    private static readonly DateTime At = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>As AAPS 3.4 writes it: numbers and booleans as such.</summary>
    private const string Status = """
        {
          "aps": "SMB", "apsConfiguration": {"use_dynamic_sensitivity": true, "DynISFAdjust": 90},
          "sensitivity": 2, "sensitivityConfiguration": {"autosens_max": "1.3"},
          "insulin": 5, "insulinConfiguration": {"insulin_oref_peak": 45},
          "smoothing": "AvgSmoothingPlugin", "pump": "Omnipod Dash", "version": "3.4.0",
          "safetyConfiguration": {"age": "adult", "treatmentssafety_maxbolus": 10.0, "nsclient_token": "secret"},
          "overviewConfiguration": {"units": "mg/dl", "age": "from another section"}
        }
        """;

    [Fact]
    public void A_status_gives_its_plugins_as_sent_and_only_the_therapy_settings()
    {
        var report = OfStatus(Status, app: "AAPS")!;

        report.Should().BeEquivalentTo(new { At, Source = AidConfigurationSource.DeviceStatus, App = "AAPS" });
        report.Configuration.Should().Be(new AidConfiguration
        {
            Version = "3.4.0",
            ApsPlugin = "SMB",
            SensitivityPlugin = "2",
            InsulinPlugin = "5",
            SmoothingPlugin = "AvgSmoothingPlugin",
            Pump = "Omnipod Dash",
            Settings = Settings("""
                {"use_dynamic_sensitivity":true,"DynISFAdjust":90,"autosens_max":"1.3","insulin_oref_peak":45,"age":"adult",
                 "treatmentssafety_maxbolus":10}
                """),
        });
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    [InlineData("""{"units":"mg/dl"}""")]
    [InlineData("""{"version":"","pump":null,"apsConfiguration":{}}""")]
    public void A_status_that_names_nothing_that_ran_gives_no_report(string configuration) =>
        OfStatus(configuration).Should().BeNull();

    [Fact]
    public void A_status_without_a_configuration_gives_no_report() =>
        AapsConfigurationReader.OfStatus(new DeviceStatusExtras { Extras = new() { ["app"] = "AAPS" } }).Should().BeNull();

    /// <summary>As AAPS 4.0.1 writes it: every synced preference as text, whatever its type.</summary>
    private const string RunningConfig = """
        {"syncedPrefs":{
          "simple_mode":"false","units":"mg/dl","treatmentssafety_maxbolus":"10.0","openapsmb_max_iob":"7.5","use_smb":"false",
          "smbinterval":"3","lgsThreshold":"65.0","Enable alternative activation of SMB always":"true","age":"adult",
          "boluswizard_percentage":"90","key_reset_boluswizard_percentage_time":"16","ns_allow_client_control":"true",
          "local_profile_data":"{\"profiles\":[]}","insulin_configuration":"{\"insulins\":[]}",
          "active_plugin_aps":"OpenAPSSMBPlugin","active_plugin_sensitivity":"SensitivityOref1Plugin",
          "active_plugin_smoothing":"NoSmoothingPlugin","active_plugin_calibration":"NoCalibrationPlugin"},
         "pump":"Dana-i","isFakingTempsByExtendedBoluses":false,"usedAutosensOnMainPhone":true,"version":"4.0.1",
         "authorizedClients":{"clientIds":["phone"],"roles":{"phone":"Admin"}}}
        """;

    [Fact]
    public void A_document_gives_its_plugins_and_therapy_settings_and_no_insulin()
    {
        var report = OfDocument(Signed(RunningConfig, "1796112000000"))!;

        report.Should().BeEquivalentTo(new
        {
            At = DateTimeOffset.FromUnixTimeMilliseconds(1796112000000).UtcDateTime,
            Source = AidConfigurationSource.SettingsDocument,
            App = "AAPS",
        });
        report.Configuration.Should().Be(new AidConfiguration
        {
            Version = "4.0.1",
            ApsPlugin = "OpenAPSSMBPlugin",
            SensitivityPlugin = "SensitivityOref1Plugin",
            SmoothingPlugin = "NoSmoothingPlugin",
            Pump = "Dana-i",
            Settings = Settings("""
                {"simple_mode":"false","treatmentssafety_maxbolus":"10.0","openapsmb_max_iob":"7.5","use_smb":"false",
                 "smbinterval":"3","lgsThreshold":"65.0","Enable alternative activation of SMB always":"true","age":"adult",
                 "boluswizard_percentage":"90","key_reset_boluswizard_percentage_time":"16",
                 "active_plugin_calibration":"NoCalibrationPlugin"}
                """),
        });
    }

    [Fact]
    public void A_setting_that_is_no_single_value_is_left_out() =>
        OfDocument("""{"runningConfig":{"version":"4","syncedPrefs":{"smbinterval":{"nested":3},"use_smb":null}}}""")!
            .Configuration.Settings.Should().BeEmpty();

    [Theory]
    [InlineData("\"2026-12-01T06:00:00Z\"", 6)]
    [InlineData("null", 8)]
    [InlineData("0", 8)]
    [InlineData("99999999999999999", 8)]
    [InlineData("\"soon\"", 8)]
    public void A_document_is_dated_by_its_signature_or_else_by_its_arrival(string signedAt, int hour) =>
        OfDocument(Signed(RunningConfig, signedAt))!.At.Should().Be(At.Date.AddHours(hour));

    [Theory]
    [InlineData("\"2026-12-01T06:00:00Z\"", 7, 6)]
    [InlineData("\"2026-12-01T09:00:00Z\"", 7, 7)]
    [InlineData("null", 7, 7)]
    public void A_document_is_dated_no_later_than_the_server_took_it(string signedAt, int writtenHour, int hour) =>
        OfDocument(Signed(RunningConfig, signedAt), writtenAt: At.Date.AddHours(writtenHour))!.At.Should().Be(At.Date.AddHours(hour));

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"runningConfig":{}}""")]
    [InlineData("""{"runningConfig":"text"}""")]
    [InlineData("""{"runningConfig":{"syncedPrefs":[]}}""")]
    public void A_document_that_cannot_be_read_gives_no_report(string signed) => OfDocument(signed).Should().BeNull();

    [Fact]
    public void Another_document_gives_no_report()
    {
        OfDocument(Signed(RunningConfig, "1"), key: "aaps-state").Should().BeNull();
        AapsConfigurationReader.OfDocument(new Settings { Key = "aaps" }, At).Should().BeNull();
    }

    [Fact]
    public void Text_the_store_cannot_hold_is_left_out_or_cut()
    {
        var configuration = OfDocument(
            """{"runningConfig":{"version":"4\u0000.0","pump":"\ud800","syncedPrefs":{"age":"\ud800dult","active_plugin_aps":"LONG"}}}"""
                .Replace("LONG", new string('x', 300)))!.Configuration;

        configuration.Version.Should().Be("4\ufffd.0");
        configuration.Pump.Should().Be("\ufffd");
        configuration.ApsPlugin.Should().Be(new string('x', 256));
        configuration.Settings["age"].GetString().Should().Be("\ufffddult");
    }

    [Fact]
    public void A_name_that_no_text_can_hold_does_not_stop_the_read() =>
        OfDocument("""{"\ud800\ud800\ud800":1,"runningConfig":{"\ud800\ud800":1,"version":"4","syncedPrefs":{"\udc00":1}}}""")!
            .Configuration.Version.Should().Be("4");

    [Theory]
    [InlineData("""{"runningConfig":{"version":"4","pump":"\\ud83d\ude00"}}""")]
    [InlineData("""{"\\ud83d\ude00\ude00\ude00":1,"runningConfig":{"version":"4"}}""")]
    public void A_lone_half_after_an_escaped_backslash_does_not_stop_the_read(string signed) =>
        OfDocument(signed)!.Configuration.Version.Should().Be("4");

    [Fact]
    public void A_number_the_store_cannot_hold_is_left_out() =>
        OfDocument("""{"runningConfig":{"syncedPrefs":{"openapsmb_max_iob":1e999999,"autosens_max":-1e999999,"autosens_min":7e-1}}}""")!
            .Configuration.Settings.Should().ContainSingle().Which.Value.GetDecimal().Should().Be(0.7m);

    [Fact]
    public void No_therapy_setting_is_listed_twice() =>
        AapsTherapyPreferences.Names.Should().OnlyHaveUniqueItems();

    private static AidConfigurationObservation? OfStatus(string configuration, string? app = null) =>
        AapsConfigurationReader.OfStatus(new DeviceStatusExtras
        {
            Timestamp = At,
            Extras = new() { ["configuration"] = Json(configuration), ["app"] = app is null ? null : Json($"\"{app}\"") },
        });

    private static AidConfigurationObservation? OfDocument(string signed, string key = "aaps", DateTime? writtenAt = null) =>
        AapsConfigurationReader.OfDocument(
            new Settings { Key = key, App = "AAPS", SrvModified = writtenAt?.ToMills(), AdditionalProperties = new() { ["signed"] = JsonSerializer.SerializeToElement(signed) } }, At);

    private static string Signed(string runningConfig, string signedAt) =>
        $$"""{"signedAt":{{signedAt}},"runningConfig":{{runningConfig}}}""";

    private static Dictionary<string, JsonElement> Settings(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
