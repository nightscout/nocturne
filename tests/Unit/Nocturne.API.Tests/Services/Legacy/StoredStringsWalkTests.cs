using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Ganss.Xss;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.Services.Legacy.Socket;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;
using V1 = Nocturne.API.Controllers.V1;
using V3 = Nocturne.API.Controllers.V3;

namespace Nocturne.API.Tests.Services.Legacy;

/// <summary>The walk <see cref="StoredStrings"/> makes of a document, and the writes that reach it.</summary>
[Trait("Category", "Unit")]
public class StoredStringsWalkTests(ITestOutputHelper output)
{
    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    [Fact]
    public void An_array_of_objects_in_an_extra_is_stored_sanitized()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Note","boluses":[{"note":"<font>x</font>","units":1.0},{"note":"plain"}]}""")!;

        Processing.PurifyDocument(treatment);

        ((JsonElement)treatment.AdditionalProperties!["boluses"]).GetRawText()
            .Should().Be("""[{"note":"x","units":1.0},{"note":"plain"}]""");
    }

    [Fact]
    public void An_array_of_arrays_in_meta_is_stored_sanitized()
    {
        var entry = JsonSerializer.Deserialize<Entry>("""{"type":"sgv","meta":{"grid":[["<font>a</font>","b"],[["<b onclick=\"x\">c</b>"]]]}}""")!;

        Processing.PurifyDocument(entry);

        ((JsonElement)entry.Meta!["grid"]).GetRawText().Should().Be("""[["a","b"],[["<b>c</b>"]]]""");
    }

    [Fact]
    public void An_array_of_objects_with_nothing_to_change_is_left_as_sent()
    {
        var entry = JsonSerializer.Deserialize<Entry>("""{"type":"sgv","meta":{"list":[{"k":"plain","n":2.50}],"tail":null}}""")!;
        var sent = entry.Meta!["list"];

        Processing.PurifyDocument(entry);

        entry.Meta["list"].Should().BeSameAs(sent);
    }

    [Fact]
    public void A_json_node_held_in_a_member_is_stored_sanitized()
    {
        var entry = new Entry { Type = "sgv", Meta = new() { ["node"] = JsonNode.Parse("""{"a":[{"k":"<font>x</font>"}],"n":1}""")! } };

        Processing.PurifyDocument(entry);

        ((JsonNode)entry.Meta["node"]).ToJsonString().Should().Be("""{"a":[{"k":"x"}],"n":1}""");
    }

    [Fact]
    public void A_document_nested_past_the_limit_is_refused_as_a_bad_request()
    {
        var entry = new Entry { Type = "sgv", Meta = Nested(1_100) };

        var refuse = () => Processing.PurifyDocument(entry);

        refuse.Should().Throw<BadHttpRequestException>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public void A_document_nested_to_the_limit_is_sanitized()
    {
        var entry = new Entry { Type = "sgv", Meta = Nested(1_000) };

        Processing.PurifyDocument(entry);

        var node = entry.Meta!;
        while (node.TryGetValue("n", out var next) && next is Dictionary<string, object> inner)
            node = inner;
        node["leaf"].Should().Be("x");
    }

    [Fact]
    public void Every_string_capable_member_of_every_stored_model_is_walked()
    {
        var roots = new[] { typeof(Entry), typeof(Treatment), typeof(DeviceStatus), typeof(Profile), typeof(Food), typeof(Nocturne.Core.Models.Activity), typeof(Settings) };
        var seen = new HashSet<Type>();
        var skipped = new List<string>();
        foreach (var root in roots)
            Reach(root, seen, skipped);

        skipped.Should().BeEmpty("a member the walk passes over holds strings Nightscout purifies");
        seen.Should().Contain(typeof(PumpStatus));
    }

    [Fact]
    public async Task A_v1_entry_replace_stores_every_string_sanitized()
    {
        Entry? saved = null;
        var entries = new Mock<IEntryService>();
        entries
            .Setup(e => e.UpdateEntryAsync(It.IsAny<string>(), It.IsAny<Entry>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Entry record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Entry record, CancellationToken _) => record);
        var controller = new V1.EntriesController(entries.Object, Processing, TimeProvider.System, NullLogger<V1.EntriesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.UpdateEntry("507f1f77bcf86cd799439011", new Entry { Type = "sgv", Sgv = 100, Notes = "<script>alert(1)</script>x", Device = "xDrip & Co" });

        saved!.Notes.Should().Be("x");
        saved.Device.Should().Be("xDrip & Co");
    }

    [Fact]
    public async Task A_v1_food_replace_stores_every_string_sanitized()
    {
        Food? saved = null;
        var foods = new Mock<IFoodService>();
        foods
            .Setup(f => f.UpdateFoodAsync("f1", It.IsAny<Food>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .Callback((string _, Food record, FoodWriteMode _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Food record, FoodWriteMode _, CancellationToken _) => record);
        var controller = new V1.FoodController(Mock.Of<IFoodRepository>(), foods.Object, Processing, NullLogger<V1.FoodController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.UpdateFood("f1", new Food { Id = "f1", Type = "food", Name = "<script>alert(1)</script>Apple", Category = "Fruit & Veg" });

        saved!.Name.Should().Be("Apple");
        saved.Category.Should().Be("Fruit & Veg");
    }

    [Fact]
    public async Task A_v3_food_replace_stores_every_string_sanitized()
    {
        Food? saved = null;
        var foods = new Mock<IFoodService>();
        foods
            .Setup(f => f.UpdateFoodAsync("5f0c00000000000000000001", It.IsAny<Food>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .Callback((string _, Food record, FoodWriteMode _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Food record, FoodWriteMode _, CancellationToken _) => record);
        var repository = new Mock<IFoodRepository>();
        repository.Setup(r => r.GetFoodByIdAsync("5f0c00000000000000000001", It.IsAny<CancellationToken>())).ReturnsAsync((Food?)null);
        var controller = new V3.FoodController(repository.Object, foods.Object, Processing, NullLogger<V3.FoodController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.UpdateFood("5f0c00000000000000000001", JsonSerializer.Deserialize<JsonElement>("""{"name":"<script>alert(1)</script>Apple","category":"Fruit & Veg","date":1765000000000}"""));

        saved!.Name.Should().Be("Apple");
        saved.Category.Should().Be("Fruit & Veg");
    }

    [Fact]
    public async Task A_socket_food_change_sanitizes_only_the_member_it_names()
    {
        var stored = new Food { Id = "f1", Name = "Toast", Category = "<font>kept</font>" };
        Food? saved = null;
        var foods = new Mock<IFoodService>();
        foods.Setup(f => f.GetFoodByIdAsync("f1", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        foods
            .Setup(f => f.UpdateFoodAsync("f1", It.IsAny<Food>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .Callback((string _, Food record, FoodWriteMode _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Food record, FoodWriteMode _, CancellationToken _) => record);

        await new FoodSocketCollection(foods.Object, Processing)
            .ChangeAsync("f1", JsonNode.Parse("""{"name":"<script>alert(1)</script>Rye"}""")!.AsObject(), [], CancellationToken.None);

        saved!.Name.Should().Be("Rye");
        saved.Category.Should().Be("<font>kept</font>");
    }

    [Fact]
    public void The_walk_costs_no_more_than_the_sanitizable_field_loop_it_replaced()
    {
        var entries = Enumerable.Range(0, 10_000)
            .Select(i => new Entry { Type = "sgv", Device = "xDrip-DexcomG6", Sgv = 100 + i % 50, Mills = 1_700_000_000_000 + i * 300_000L, Notes = "BG < 70 & falling", Direction = "Flat" })
            .ToList();
        var raw = MainSanitizer();
        var walk = () => entries.ForEach(Processing.PurifyDocument);
        var reflection = () => entries.ForEach(entry => SanitizableFieldLoop(entry, Processing.SanitizeHtml));
        var reflectionWithItsSanitizer = () => entries.ForEach(entry => SanitizableFieldLoop(entry, text => raw.Sanitize(text)));

        var walkMedian = Median(walk);
        var reflectionMedian = Median(reflection);
        var withSanitizerMedian = Median(reflectionWithItsSanitizer, warmUps: 1, runs: 3);

        output.WriteLine($"10,000 entries, medians: walk {walkMedian:F1} ms and today's loop with the shared sanitizer {reflectionMedian:F1} ms (7 runs); today's loop with today's sanitizer {withSanitizerMedian:F1} ms (3 runs)");
        walkMedian.Should().BeLessThanOrEqualTo(reflectionMedian * 1.25);
        walkMedian.Should().BeLessThanOrEqualTo(withSanitizerMedian * 1.25);
        entries.Should().OnlyContain(entry => entry.Notes == "BG < 70 & falling");
    }

    [Fact]
    public void The_guard_sees_a_string_held_in_a_struct() =>
        HoldsStrings(typeof(Marker), new HashSet<Type>()).Should().BeTrue();

    [Fact]
    public void A_named_change_matches_the_wire_name_and_the_member_name_and_nothing_else()
    {
        var document = new Wire { Text = Script, Plain = Script, Other = Script };

        Processing.SanitizeNamed(document, ["wire_name", "Plain"]);

        document.Text.Should().Be("x");
        document.Plain.Should().Be("x");
        document.Other.Should().Be(Script);
    }

    [Fact]
    public void A_walk_passes_over_indexers_write_only_members_and_objects_it_does_not_own()
    {
        var document = new Odd();
        var body = document.Body;

        Processing.PurifyDocument(document);

        document.Text.Should().Be("x");
        document.Items.Should().Equal("x");
        document.Map["k"].Should().Be("x");
        document.Body.Should().BeSameAs(body);
        body.FileName.Should().Be(Script);
        document.Mark.Text.Should().Be(Script);
    }

    [Fact]
    public void A_chain_of_typed_objects_is_walked_to_the_limit_and_refused_past_it()
    {
        var walked = Chain(1_024);
        Processing.PurifyDocument(walked);
        Last(walked).Text.Should().Be("x");

        var refuse = () => Processing.PurifyDocument(Chain(1_025));

        refuse.Should().Throw<BadHttpRequestException>().WithMessage("*complexity limit*");
    }

    [Fact]
    public void A_json_node_with_nothing_to_change_is_left_as_sent()
    {
        var node = JsonNode.Parse("""{"a":[{"k":"plain"}]}""")!;
        var entry = new Entry { Type = "sgv", Meta = new() { ["node"] = node } };

        Processing.PurifyDocument(entry);

        entry.Meta["node"].Should().BeSameAs(node);
    }

    private const string Script = "<script>alert(1)</script>x";

    public sealed class Wire
    {
        [System.Text.Json.Serialization.JsonPropertyName("wire_name")]
        public string? Text { get; set; }

        public string? Plain { get; set; }

        public string? Other { get; set; }
    }

    public struct Marker
    {
        public string? Text { get; set; }
    }

    public sealed class Odd
    {
        public string? this[int index]
        {
            get => Script;
            set { }
        }

        public string? WriteOnly
        {
            set { }
        }

        public string? ReadOnly => Script;

        public string? Text { get; set; } = Script;

        public List<string> Items { get; } = [Script];

        public Dictionary<string, string> Map { get; } = new() { ["k"] = Script };

        public System.Diagnostics.ProcessStartInfo Body { get; } = new() { FileName = Script };

        public Marker Mark { get; set; } = new() { Text = Script };
    }

    public sealed class Link
    {
        public Link? Next { get; set; }

        public string? Text { get; set; }
    }

    private static Link Chain(int length)
    {
        var head = new Link { Text = Script };
        for (var i = 1; i < length; i++)
            head = new Link { Next = head };
        return head;
    }

    private static Link Last(Link head)
    {
        while (head.Next is not null)
            head = head.Next;
        return head;
    }

    private static Dictionary<string, object> Nested(int levels)
    {
        var node = new Dictionary<string, object> { ["leaf"] = "<script>alert(1)</script>x" };
        for (var i = 0; i < levels; i++)
            node = new Dictionary<string, object> { ["n"] = node };
        return node;
    }

    private static void Reach(Type type, HashSet<Type> seen, List<string> skipped)
    {
        if (!seen.Add(type))
            return;

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
                continue;

            if (StoredStrings.IsSkipped(property.PropertyType) && HoldsStrings(property.PropertyType, new HashSet<Type>()))
                skipped.Add($"{type.Name}.{property.Name} ({property.PropertyType})");

            foreach (var inner in Types(property.PropertyType).Where(t => t.Namespace?.StartsWith("Nocturne.", StringComparison.Ordinal) == true && t.IsClass))
                Reach(inner, seen, skipped);
        }
    }

    private static IEnumerable<Type> Types(Type type)
    {
        yield return type;
        foreach (var argument in type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments())
        {
            foreach (var inner in Types(argument))
                yield return inner;
        }
    }

    private static bool HoldsStrings(Type type, HashSet<Type> visiting)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(string) || underlying == typeof(object) || underlying == typeof(JsonElement) || typeof(JsonNode).IsAssignableFrom(underlying))
            return true;
        if (!visiting.Add(underlying))
            return false;
        if (underlying.IsArray)
            return HoldsStrings(underlying.GetElementType()!, visiting);
        if (underlying.IsGenericType)
            return underlying.GetGenericArguments().Any(argument => HoldsStrings(argument, visiting));
        if (underlying.Namespace?.StartsWith("Nocturne.", StringComparison.Ordinal) == true)
            return underlying.GetProperties().Any(property => HoldsStrings(property.PropertyType, visiting));
        return false;
    }

    private static double Median(Action run, int warmUps = 3, int runs = 7)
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

    private static HtmlSanitizer MainSanitizer()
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

    private static readonly HashSet<string> MarkedOnMain = ["Type", "Device"];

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

        var marked = allStringProperties.Where(p => MarkedOnMain.Contains(p.Name)).ToList();
        return marked.Any() ? marked : allStringProperties;
    }
}
