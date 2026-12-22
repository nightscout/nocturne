using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Constants.Tests;

/// <summary>
/// A current glucose reading is stale past <see cref="GlucoseConstants.StaleAfterMinutes"/> on every surface. The
/// server serves that age, and a client that cannot link the constant declares it once, in a file named in
/// <see cref="Homes"/>, which <see cref="GlucoseMirrorTests"/> holds to the same number. Any other number given to a
/// name about being stale or fresh fails here until it is the shared age or an entry of <see cref="OtherAges"/>.
/// </summary>
/// <remarks>
/// It reads names, so it does not see an age whose name says neither <c>stale</c> nor <c>fresh</c>, or a bare number
/// in a comparison. The entries of <see cref="OtherAges"/> it could not have found are there to state their reason.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class StaleAgeGuardTests
{
    private const string Alerts = "The alert engine's bound, counted from arrival and pinned across C#, Rust and stored rules.";
    private const string Sleep = "How far from a sleep time a past reading may lie, not the age of the current one.";
    private const string ClockSetting = "The default of a setting a person sets per clock face.";
    private const string Notice = "How long a background check's notice stands, not the age of a reading.";
    private const string Process = "The age of a process's report, not of a reading.";
    private const string Counted = "A count of missed intervals, not an age.";

    private static readonly (string File, string Name)[] Homes =
    [
        ("src/Core/Nocturne.Core.Constants/GlucoseConstants.cs", "StaleAfterMinutes"),
        ("src/Web/packages/ui/src/lib/glucose.ts", "STALE_AFTER_MINUTES"),
        ("src/Taskbar/mod.wh.cpp", "kStaleAfterMinutes"),
        ("src/Pebble/src/pkjs/summary.js", "DEFAULT_STALE_AFTER_MILLS"),
        ("src/Pebble/watch/core/src/state.rs", "DEFAULT_STALE_AFTER"),
    ];

    private static readonly (string File, string Name, string Reason)[] OtherAges =
    [
        ("src/Core/Nocturne.Core.Models/Alerts/AlertRuleGlucoseFreshness.cs", "DefaultMinutes", Alerts),
        ("crates/nocturne-alerts-core/src/eval/glucose.rs", "DEFAULT_GLUCOSE_FRESHNESS", Alerts),
        ("crates/nocturne-alerts-core/src/eval/glucose.rs", "MAX_GLUCOSE_FRESHNESS_MINUTES", Alerts),
        ("src/API/Nocturne.API/Services/Alerts/SensorStateReports.cs", "MaxAge", Alerts),
        ("src/API/Nocturne.API/Configuration/AlertEvaluationOptions.cs", "PumpFreshnessThreshold",
            "The age of a pump snapshot, not of a glucose reading."),
        ("src/Web/packages/charts/src/staleness.ts", "PUMP_SYNC_STALE_MS",
            "The time since the pump last synced, not the age of a glucose reading."),
        ("src/Core/Nocturne.Core.Models/ClockFaceModels.cs", "StaleMinutes", ClockSetting),
        ("src/Web/packages/app/src/lib/components/clock-builder/DisplaySettings.svelte", "staleMinutes", ClockSetting),
        ("src/API/Nocturne.API/Services/BolusWizard/BwpSandbox.cs", "CurrentForMills",
            "The bolus wizard preview mirrors Nightscout."),
        ("src/Core/Nocturne.Core.Clinical/Sleep/SleepReportCalculator.cs", "GlucoseStalenessLimit", Sleep),
        ("src/Web/packages/app/src/lib/components/reports/sleep/single-night/Hypnogram.svelte", "GLUCOSE_STALENESS_MS", Sleep),
        ("src/API/Nocturne.API/Services/Alerts/AlertChannelNotice.cs", "Freshness", Notice),
        ("src/API/Nocturne.API/Services/Alerts/ClockAnomalyNotice.cs", "Freshness", Notice),
        ("src/API/Nocturne.API/Services/Platform/BotHealthService.cs", "StalenessThreshold", Process),
        ("src/API/Nocturne.API/Services/Relay/RelayHealth.cs", "StaleReport", Process),
        ("src/API/Nocturne.API/Controllers/V4/PlatformAdmin/TenantUsageController.cs", "DefaultStaleMinutes",
            "The time since a connector last synced."),
        ("src/API/Nocturne.API/Services/Connectors/DataSourceService.cs", "defaultStale",
            "The time since a data source last sent anything."),
        ("src/Connectors/Nocturne.Connectors.CareLink/Configurations/CareLinkConstants.cs", "StaleDataThresholdMinutes",
            "The age of a pump upload past which the CareLink connector publishes nothing from it."),
        ("src/Web/packages/app/src/lib/stores/realtime-store.svelte.ts", "DATA_STALE_MS",
            "How long a hidden page's data stands before it is read again."),
        ("src/API/Nocturne.API/Services/Monitoring/LegacyFallbackRules.cs", "StaleAfterLifespans", Counted),
        ("src/Services/Nocturne.Services.Demo/Services/DemoDataHostedService.cs", "StaleAfterMissedReadings", Counted),
        ("src/Web/packages/app/src/lib/stores/public-clock-store.svelte.ts", "STALE_AFTER_FAILED_POLLS", Counted),
    ];

    /// <summary>Each connector declares how long it may go without a sync, a slower clock than its readings'.</summary>
    private const string ConnectorSyncAge = "DefaultStaleThresholdMinutes";

    private static readonly string[] Extensions = [".cs", ".ts", ".svelte", ".js", ".rs", ".cpp"];

    private static readonly string[] SkippedParts =
    [
        "/vendor/", "/locales/", "/generated/", "/.svelte-kit/", "/dist/", "/build/", "/target/", "/test/", "/tests/",
        "/test-stubs/", ".test.", ".generated.",
    ];

    /// <summary>Longer lines are bundled or encoded text, which the pattern would take minutes to search.</summary>
    private const int LongestLine = 1000;

    [GeneratedRegex(
        @"\b(?<name>\w*(?:stale|(?<!re)fresh)\w*)\??\s*(?:\{[^}]*\}\s*)?(?::\s*[a-z][\w.]*\s*)?(?:=|\?\?|:)\s*(?:(?:TimeSpan|TimeDelta|Duration)[\w.:]*\(\s*)?[1-9]",
        RegexOptions.IgnoreCase)]
    private static partial Regex Age();

    [Fact]
    public void AGlucoseReadingHasOneStaleAge()
    {
        var known = Homes.Concat(OtherAges.Select(age => (age.File, age.Name))).ToHashSet();

        var found = SourceFiles()
            .SelectMany(file => AgesIn(File.ReadAllText(Path.Combine(RepoTree.Root, file)), file)
                .Select(name => (File: file, Name: name)))
            .ToHashSet();

        found.Where(age => age.Name != ConnectorSyncAge && !known.Contains(age))
            .Should().BeEmpty(
                "a reading's stale age is GlucoseConstants.StaleAfterMinutes or the age the server serves; "
                + "an age of something else is named in OtherAges with its reason");
        Homes.Should().BeSubsetOf(found, "a home the scan does not find is one it does not guard");
    }

    [Fact]
    public void EveryNamedAgeStillExists()
    {
        foreach (var (file, name, _) in OtherAges)
            Regex.IsMatch(File.ReadAllText(Path.Combine(RepoTree.Root, file)), $@"\b{name}\b")
                .Should().BeTrue($"{file} is listed for {name}; remove the entry with the declaration");
    }

    [Theory]
    [InlineData("private const int StaleMinutes = 15;")]
    [InlineData("TimeAgoHelper.IsStale(at, staleMinutes: 15)")]
    [InlineData("public int StaleMinutes { get; set; } = 15;")]
    [InlineData("static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);")]
    [InlineData("const STALE_MS = 10 * 60 * 1000;")]
    [InlineData("settings.staleMinutes ?? 13")]
    [InlineData("pub const STALE_AFTER: u16 = 25 * 60;")]
    [InlineData("- staleAfterSeconds: 600")]
    public void TheScanSeesAnAge(string line) => AgesIn(line, "a.cs").Should().ContainSingle();

    [Theory]
    [InlineData("const REFRESH_MS = 5 * 60_000;")]
    [InlineData("int staleAfterSeconds = 0;")]
    [InlineData("staleMinutes = GlucoseConstants.StaleAfterMinutes")]
    [InlineData("Color StaleColor = Color.FromArgb(255, 128, 128, 128);")]
    public void TheScanPassesWhatIsNoAge(string line) => AgesIn(line, "a.cs").Should().BeEmpty();

    private static IEnumerable<string> AgesIn(string text, string file)
    {
        // A Rust module's unit tests close its file.
        var source = file.EndsWith(".rs", StringComparison.Ordinal) ? text.Split("#[cfg(test)]")[0] : text;
        return source.Split('\n')
            .Where(line => line.Length <= LongestLine)
            .SelectMany(line => Age().Matches(line))
            .Select(match => match.Groups["name"].Value);
    }

    private static IEnumerable<string> SourceFiles() =>
        new[] { "src", "crates" }
            .SelectMany(directory => RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, directory)))
            .Where(path => Extensions.Contains(Path.GetExtension(path)))
            .Select(path => Path.GetRelativePath(RepoTree.Root, path).Replace('\\', '/'))
            .Where(path => !SkippedParts.Any(part => path.Contains(part, StringComparison.Ordinal)));
}
