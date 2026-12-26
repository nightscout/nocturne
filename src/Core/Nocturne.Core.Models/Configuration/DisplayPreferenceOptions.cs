using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>The glucose units a person may display. The wire names are what a saved preference or clock face holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GlucoseUnitsPreference>))]
public enum GlucoseUnitsPreference
{
    [EnumMember(Value = GlucoseUnitDefaults.MgDl), JsonStringEnumMemberName(GlucoseUnitDefaults.MgDl)] MgDl,
    [EnumMember(Value = GlucoseUnitDefaults.Mmol), JsonStringEnumMemberName(GlucoseUnitDefaults.Mmol)] Mmol,
}

/// <summary>The clock formats a person may display. The wire names are what a saved preference or clock face holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TimeFormatPreference>))]
public enum TimeFormatPreference
{
    [EnumMember(Value = "12"), JsonStringEnumMemberName("12")] TwelveHour,
    [EnumMember(Value = "24"), JsonStringEnumMemberName("24")] TwentyFourHour,
}

/// <summary>The name shown for the long-term glucose average. The wire names are what a saved preference holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<A1cNamePreference>))]
public enum A1cNamePreference
{
    [EnumMember(Value = "HbA1c"), JsonStringEnumMemberName("HbA1c")] HbA1c,
    [EnumMember(Value = "A1c"), JsonStringEnumMemberName("A1c")] A1c,
}

/// <summary>The units an A1c is displayed in. The wire names are what a saved preference holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<A1cUnitsPreference>))]
public enum A1cUnitsPreference
{
    [EnumMember(Value = "percent"), JsonStringEnumMemberName("percent")] Percent,
    [EnumMember(Value = "mmol/mol"), JsonStringEnumMemberName("mmol/mol")] MmolPerMol,
}

/// <summary>How insulin-to-carb ratios are written. The wire names are what a saved preference holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CarbRatioFormatPreference>))]
public enum CarbRatioFormatPreference
{
    [EnumMember(Value = "1:x"), JsonStringEnumMemberName("1:x")] GramsPerUnitRatio,
    [EnumMember(Value = "g/U"), JsonStringEnumMemberName("g/U")] GramsPerUnit,
    [EnumMember(Value = "U/10g"), JsonStringEnumMemberName("U/10g")] UnitsPerTenGrams,
}

/// <summary>
/// The units food energy is displayed in. The wire names are what a saved preference holds; the
/// empty name follows the region format (<see cref="EnergyUnits.OfRegion"/>).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<EnergyUnitPreference>))]
public enum EnergyUnitPreference
{
    [EnumMember(Value = ""), JsonStringEnumMemberName("")] FollowRegion,
    [EnumMember(Value = "kJ"), JsonStringEnumMemberName("kJ")] Kilojoules,
    [EnumMember(Value = "kcal"), JsonStringEnumMemberName("kcal")] Kilocalories,
}

/// <summary>The colour themes a person may choose. The wire names are what a saved preference holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ColorThemePreference>))]
public enum ColorThemePreference
{
    [EnumMember(Value = "nocturne"), JsonStringEnumMemberName("nocturne")] Nocturne,
    [EnumMember(Value = "trio"), JsonStringEnumMemberName("trio")] Trio,
    [EnumMember(Value = "aaps"), JsonStringEnumMemberName("aaps")] Aaps,
    [EnumMember(Value = "classic"), JsonStringEnumMemberName("classic")] Classic,
    [EnumMember(Value = "nightscout"), JsonStringEnumMemberName("nightscout")] Nightscout,
}

/// <summary>Where the colours of the glucose ranges come from. The wire names are what a saved preference holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GlucoseRangePalettePreference>))]
public enum GlucoseRangePalettePreference
{
    [EnumMember(Value = "theme"), JsonStringEnumMemberName("theme")] Theme,
    [EnumMember(Value = "clarity"), JsonStringEnumMemberName("clarity")] Clarity,
}

/// <summary>
/// The regional formats a person may choose, each a BCP-47 tag that drives date ordering, month and
/// weekday names and the first day of the week. The wire names are what a saved preference holds;
/// the empty name follows the display language.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RegionFormatPreference>))]
public enum RegionFormatPreference
{
    [EnumMember(Value = ""), JsonStringEnumMemberName("")] FollowLanguage,
    [EnumMember(Value = "en-US"), JsonStringEnumMemberName("en-US")] EnUs,
    [EnumMember(Value = "en-GB"), JsonStringEnumMemberName("en-GB")] EnGb,
    [EnumMember(Value = "en-AU"), JsonStringEnumMemberName("en-AU")] EnAu,
    [EnumMember(Value = "en-CA"), JsonStringEnumMemberName("en-CA")] EnCa,
    [EnumMember(Value = "en-IE"), JsonStringEnumMemberName("en-IE")] EnIe,
    [EnumMember(Value = "en-NZ"), JsonStringEnumMemberName("en-NZ")] EnNz,
    [EnumMember(Value = "en-ZA"), JsonStringEnumMemberName("en-ZA")] EnZa,
    [EnumMember(Value = "de-DE"), JsonStringEnumMemberName("de-DE")] DeDe,
    [EnumMember(Value = "fr-FR"), JsonStringEnumMemberName("fr-FR")] FrFr,
    [EnumMember(Value = "es-ES"), JsonStringEnumMemberName("es-ES")] EsEs,
    [EnumMember(Value = "it-IT"), JsonStringEnumMemberName("it-IT")] ItIt,
    [EnumMember(Value = "nl-NL"), JsonStringEnumMemberName("nl-NL")] NlNl,
    [EnumMember(Value = "pl-PL"), JsonStringEnumMemberName("pl-PL")] PlPl,
    [EnumMember(Value = "pt-PT"), JsonStringEnumMemberName("pt-PT")] PtPt,
    [EnumMember(Value = "pt-BR"), JsonStringEnumMemberName("pt-BR")] PtBr,
    [EnumMember(Value = "sv-SE"), JsonStringEnumMemberName("sv-SE")] SvSe,
    [EnumMember(Value = "nb-NO"), JsonStringEnumMemberName("nb-NO")] NbNo,
    [EnumMember(Value = "da-DK"), JsonStringEnumMemberName("da-DK")] DaDk,
    [EnumMember(Value = "fi-FI"), JsonStringEnumMemberName("fi-FI")] FiFi,
    [EnumMember(Value = "cs-CZ"), JsonStringEnumMemberName("cs-CZ")] CsCz,
    [EnumMember(Value = "ru-RU"), JsonStringEnumMemberName("ru-RU")] RuRu,
    [EnumMember(Value = "ja-JP"), JsonStringEnumMemberName("ja-JP")] JaJp,
}

/// <summary>
/// Pulls the enums of the constrained display preferences into the generated client, which is where
/// the web reads their values from. Of the response the web reads only <see cref="RegionEnergyUnits"/>.
/// </summary>
public class DisplayPreferenceOptionsMetadata
{
    public IReadOnlyList<GlucoseUnitsPreference> GlucoseUnits { get; set; } = Enum.GetValues<GlucoseUnitsPreference>();

    public IReadOnlyList<TimeFormatPreference> TimeFormats { get; set; } = Enum.GetValues<TimeFormatPreference>();

    public IReadOnlyList<A1cNamePreference> A1cNames { get; set; } = Enum.GetValues<A1cNamePreference>();

    public IReadOnlyList<A1cUnitsPreference> A1cUnits { get; set; } = Enum.GetValues<A1cUnitsPreference>();

    public IReadOnlyList<CarbRatioFormatPreference> CarbRatioFormats { get; set; } = Enum.GetValues<CarbRatioFormatPreference>();

    public IReadOnlyList<EnergyUnitPreference> EnergyUnits { get; set; } = Enum.GetValues<EnergyUnitPreference>();

    public IReadOnlyList<ColorThemePreference> ColorThemes { get; set; } = Enum.GetValues<ColorThemePreference>();

    public IReadOnlyList<GlucoseRangePalettePreference> GlucoseRangePalettes { get; set; } = Enum.GetValues<GlucoseRangePalettePreference>();

    public IReadOnlyList<RegionFormatPreference> RegionFormats { get; set; } = Enum.GetValues<RegionFormatPreference>();

    /// <summary>
    /// The energy unit of every region format. Served whole rather than resolved per person: the
    /// format on screen can be one the server does not hold (a guest's own) or one chosen a moment ago
    /// in another tab.
    /// </summary>
    public IReadOnlyList<RegionEnergyUnit> RegionEnergyUnits { get; set; } =
        [.. Enum.GetValues<RegionFormatPreference>().Select(region => new RegionEnergyUnit(region, Configuration.EnergyUnits.OfRegion(region)))];
}
