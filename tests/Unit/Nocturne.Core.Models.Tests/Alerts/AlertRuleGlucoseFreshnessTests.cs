using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Guard")]
public class AlertRuleGlucoseFreshnessTests
{
    private static readonly string GlucoseSource =
        Path.Combine(RepoTree.Root, "crates", "nocturne-alerts-core", "src", "eval", "glucose.rs");

    [Fact]
    public void The_default_is_the_engines_default()
    {
        var path = GlucoseSource;
        File.Exists(path).Should().BeTrue($"the engine source {path} holds the default bound");

        var match = Regex.Match(
            File.ReadAllText(path),
            @"pub const DEFAULT_GLUCOSE_FRESHNESS:\s*TimeDelta\s*=\s*TimeDelta::minutes\((\d+)\)");
        match.Success.Should().BeTrue("glucose.rs declares DEFAULT_GLUCOSE_FRESHNESS in whole minutes");

        AlertRuleGlucoseFreshness.DefaultMinutes.Should().Be(int.Parse(match.Groups[1].Value));
    }

    [Fact]
    public void The_maximum_is_the_engines_maximum()
    {
        var path = GlucoseSource;
        File.Exists(path).Should().BeTrue($"the engine source {path} holds the maximum bound");

        var match = Regex.Match(File.ReadAllText(path), @"pub const MAX_GLUCOSE_FRESHNESS_MINUTES:\s*i64\s*=\s*(\d+)");
        match.Success.Should().BeTrue("glucose.rs declares MAX_GLUCOSE_FRESHNESS_MINUTES");

        AlertRuleGlucoseFreshness.MaxMinutes.Should().Be(int.Parse(match.Groups[1].Value));
    }
}
