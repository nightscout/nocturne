using System.Diagnostics;
using System.Reflection;
using Ganss.Xss;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Performance.Tests;

/// <summary>
/// The stored-string walk (<see cref="DocumentProcessingService.PurifyDocument"/>) over 10,000 entries,
/// against a copy of the <c>[Sanitizable]</c> field loop it replaced, run in the same process: once with
/// the shared sanitizer and once with the loop's own sanitizer and allow-list. The bound is against the
/// replaced code as it ran, loop and sanitizer together; the shared-sanitizer run is printed only, since
/// the walk visits every string where the loop read two.
/// </summary>
public class StoredStringsWalkBudgetTests(ITestOutputHelper output)
{
    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    [Fact]
    [Trait("Category", "Performance")]
    public void TheWalk_CostsNoMoreThanTheSanitizableFieldLoopItReplaced()
    {
        var entries = Enumerable.Range(0, 10_000)
            .Select(i => new Entry { Type = "sgv", Device = "xDrip-DexcomG6", Sgv = 100 + i % 50, Mills = 1_700_000_000_000 + i * 300_000L, Notes = "BG < 70 & falling", Direction = "Flat" })
            .ToList();
        var raw = ReplacedSanitizer();
        var walk = () => entries.ForEach(Processing.PurifyDocument);
        var reflection = () => entries.ForEach(entry => SanitizableFieldLoop(entry, Processing.SanitizeHtml));
        var reflectionWithItsSanitizer = () => entries.ForEach(entry => SanitizableFieldLoop(entry, text => raw.Sanitize(text)));

        var walkMedian = Median(walk);
        var reflectionMedian = Median(reflection);
        var withSanitizerMedian = Median(reflectionWithItsSanitizer, warmUps: 1, runs: 3);

        output.WriteLine($"10,000 entries, medians: walk {walkMedian:F1} ms and the replaced loop with the shared sanitizer {reflectionMedian:F1} ms (7 runs); the replaced loop with its own sanitizer {withSanitizerMedian:F1} ms (3 runs)");
        Assert.True(walkMedian <= withSanitizerMedian * 1.25, $"walk {walkMedian:F1} ms against the replaced loop's {withSanitizerMedian:F1} ms");
        Assert.All(entries, entry => Assert.Equal("BG < 70 & falling", entry.Notes));

        static double Median(Action run, int warmUps = 3, int runs = 7)
        {
            for (var i = 0; i < warmUps; i++)
                run();

            var times = new List<double>();
            for (var i = 0; i < runs; i++)
            {
                var start = Stopwatch.GetTimestamp();
                run();
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            times.Sort();
            return times[runs / 2];
        }
    }

    private static HtmlSanitizer ReplacedSanitizer()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in new[] { "img", "b", "i", "u", "strong", "em", "a", "br", "p", "span", "div" })
            sanitizer.AllowedTags.Add(tag);
        sanitizer.AllowedAttributes.Clear();
        foreach (var attribute in new[] { "class", "style", "title", "alt" })
            sanitizer.AllowedAttributes.Add(attribute);
        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto" })
            sanitizer.AllowedSchemes.Add(scheme);
        return sanitizer;
    }

    private static readonly HashSet<string> MarkedSanitizable = ["Type", "Device"];

    private static void SanitizableFieldLoop(Entry document, Func<string, string> sanitize)
    {
        foreach (var field in SanitizableFields(document))
        {
            if (!string.IsNullOrWhiteSpace(field.Value))
            {
                var sanitized = sanitize(field.Value);
                SanitizableProperties(document).FirstOrDefault(p => p.Name == field.Key)?.SetValue(document, sanitized);
            }
        }
    }

    private static Dictionary<string, string?> SanitizableFields(Entry document)
    {
        var fields = new Dictionary<string, string?>();
        foreach (var property in SanitizableProperties(document))
        {
            var value = property.GetValue(document) as string;
            if (!string.IsNullOrEmpty(value))
                fields.Add(property.Name, value);
        }

        return fields;
    }

    private static IEnumerable<PropertyInfo> SanitizableProperties(Entry document)
    {
        var allStringProperties = document
            .GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string) && p.CanRead && p.CanWrite)
            .ToList();

        var marked = allStringProperties.Where(p => MarkedSanitizable.Contains(p.Name)).ToList();
        return marked.Any() ? marked : allStringProperties;
    }
}
