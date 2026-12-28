using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Core.Models.Tests.Configuration;

[Trait("Category", "Unit")]
public class DisplayPreferenceOptionsTests
{
    private const string Outsider = "not-a-choice";

    public static TheoryData<string, Type, Action<UserDisplayPreferences, string>> Sets => new()
    {
        { "glucoseUnits", typeof(GlucoseUnitsPreference), (p, v) => p.GlucoseUnits = v },
        { "timeFormat", typeof(TimeFormatPreference), (p, v) => p.TimeFormat = v },
        { "a1cName", typeof(A1cNamePreference), (p, v) => p.A1cName = v },
        { "a1cUnits", typeof(A1cUnitsPreference), (p, v) => p.A1cUnits = v },
        { "carbRatioFormat", typeof(CarbRatioFormatPreference), (p, v) => p.CarbRatioFormat = v },
        { "energyUnit", typeof(EnergyUnitPreference), (p, v) => p.EnergyUnit = v },
        { "colorTheme", typeof(ColorThemePreference), (p, v) => p.ColorTheme = v },
        { "glucoseRangePalette", typeof(GlucoseRangePalettePreference), (p, v) => p.GlucoseRangePalette = v },
        { "regionFormat", typeof(RegionFormatPreference), (p, v) => p.RegionFormat = v },
    };

    [Theory]
    [MemberData(nameof(Sets))]
    public void A_set_accepts_every_wire_name_of_its_enum(string field, Type enumType, Action<UserDisplayPreferences, string> assign)
    {
        _ = field;
        foreach (var name in EnumWireNames.Names(enumType))
        {
            var prefs = new UserDisplayPreferences();
            assign(prefs, name);

            prefs.Validate().Should().BeNull($"'{name}' is a wire name of {enumType.Name}");
        }
    }

    [Theory]
    [MemberData(nameof(Sets))]
    public void A_set_refuses_a_value_outside_its_enum(string field, Type enumType, Action<UserDisplayPreferences, string> assign)
    {
        _ = enumType;
        var prefs = new UserDisplayPreferences();
        assign(prefs, Outsider);

        prefs.Validate().Should().StartWith($"{field}: '{Outsider}' is not allowed.");
    }

    [Theory]
    [MemberData(nameof(Sets))]
    public void A_set_refuses_the_name_of_a_member_that_is_not_its_wire_name(string field, Type enumType, Action<UserDisplayPreferences, string> assign)
    {
        var memberName = Enum.GetNames(enumType).Except(EnumWireNames.Names(enumType)).FirstOrDefault();
        if (memberName is null)
        {
            return;
        }
        var prefs = new UserDisplayPreferences();
        assign(prefs, memberName);

        prefs.Validate().Should().StartWith($"{field}: '{memberName}' is not allowed.");
    }

    public static TheoryData<Type> Enums => new(typeof(GlucoseUnitsPreference), typeof(TimeFormatPreference),
        typeof(A1cNamePreference), typeof(A1cUnitsPreference), typeof(CarbRatioFormatPreference),
        typeof(EnergyUnitPreference), typeof(ColorThemePreference), typeof(GlucoseRangePalettePreference),
        typeof(RegionFormatPreference));

    [Theory]
    [MemberData(nameof(Enums))]
    public void A_wire_name_is_what_the_serialiser_writes_and_parses_back_to_its_member(Type enumType) =>
        typeof(DisplayPreferenceOptionsTests)
            .GetMethod(nameof(CheckWireNames), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(enumType)
            .Invoke(null, null);

    private static void CheckWireNames<T>() where T : struct, Enum
    {
        foreach (var field in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var value = (T)field.GetValue(null)!;
            var name = field.GetCustomAttribute<EnumMemberAttribute>()!.Value;

            field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()!.Name.Should().Be(name, "{0}.{1}", typeof(T).Name, field.Name);
            JsonSerializer.Serialize(value).Should().Be(JsonSerializer.Serialize(name), "{0}.{1}", typeof(T).Name, field.Name);
            JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(name)).Should().Be(value, "{0}.{1}", typeof(T).Name, field.Name);
            EnumWireNames<T>.Parse(name).Should().Be(value, "{0}.{1}", typeof(T).Name, field.Name);
        }
    }

    [Fact]
    public void The_wire_names_are_the_strings_preferences_were_stored_with()
    {
        EnumWireNames.Names(typeof(GlucoseUnitsPreference)).Should().Equal("mg/dl", "mmol");
        EnumWireNames.Names(typeof(TimeFormatPreference)).Should().Equal("12", "24");
        EnumWireNames.Names(typeof(A1cNamePreference)).Should().Equal("HbA1c", "A1c");
        EnumWireNames.Names(typeof(A1cUnitsPreference)).Should().Equal("percent", "mmol/mol");
        EnumWireNames.Names(typeof(CarbRatioFormatPreference)).Should().Equal("1:x", "g/U", "U/10g");
        EnumWireNames.Names(typeof(EnergyUnitPreference)).Should().Equal("", "kJ", "kcal");
        EnumWireNames.Names(typeof(ColorThemePreference)).Should().Equal("nocturne", "trio", "aaps", "classic", "nightscout");
        EnumWireNames.Names(typeof(GlucoseRangePalettePreference)).Should().Equal("theme", "clarity");
        EnumWireNames.Names(typeof(RegionFormatPreference)).Should().Equal(
            "", "en-US", "en-GB", "en-AU", "en-CA", "en-IE", "en-NZ", "en-ZA", "de-DE", "fr-FR", "es-ES", "it-IT",
            "nl-NL", "pl-PL", "pt-PT", "pt-BR", "sv-SE", "nb-NO", "da-DK", "fi-FI", "cs-CZ", "ru-RU", "ja-JP");
    }

    [Fact]
    public void A_blob_stored_with_the_old_wire_strings_round_trips_unchanged()
    {
        const string stored = """
            {"glucoseUnits":"mmol","a1cName":"A1c","a1cUnits":"mmol/mol","carbRatioFormat":"U/10g","timeFormat":"24","regionFormat":"","energyUnit":"kJ","colorTheme":"nightscout","glucoseRangePalette":"clarity"}
            """;

        var prefs = UserDisplayPreferences.Deserialize(stored);

        prefs.Validate().Should().BeNull();
        JsonSerializer.Deserialize<Dictionary<string, string?>>(prefs.Serialize())!
            .Where(pair => pair.Value is not null)
            .ToDictionary()
            .Should().BeEquivalentTo(JsonSerializer.Deserialize<Dictionary<string, string>>(stored));
    }

    [Fact]
    public void A_stored_value_outside_its_enum_still_loads_the_other_preferences()
    {
        var prefs = UserDisplayPreferences.Deserialize("""{"colorTheme":"midnight","glucoseUnits":"mmol"}""");

        prefs.ColorTheme.Should().Be("midnight");
        prefs.GlucoseUnits.Should().Be("mmol");
    }
}
