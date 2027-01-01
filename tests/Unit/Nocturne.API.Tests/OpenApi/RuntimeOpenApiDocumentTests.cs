using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Nocturne.API.Configuration;
using Nocturne.API.OpenApi;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// One host and one read of each of its documents: the API refuses a client that asks for them more than
/// 30 times a minute.
/// </summary>
public sealed class RuntimeOpenApiDocuments : AuthenticationTestFactory
{
    private readonly ConcurrentDictionary<string, Lazy<Task<JsonElement>>> _documents = new();

    public Task<JsonElement> ReadAsync(string name) =>
        _documents.GetOrAdd(name, key => new(() => RequestAsync(key))).Value;

    private async Task<JsonElement> RequestAsync(string name)
    {
        using var client = CreateClient();
        using var response = await client.GetAsync($"/openapi/{name}.json");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }
}

/// <summary>
/// The runtime documents Scalar renders, read as a client reads them.
/// </summary>
public sealed class RuntimeOpenApiDocumentTests : IClassFixture<RuntimeOpenApiDocuments>
{
    private readonly RuntimeOpenApiDocuments _factory;

    public RuntimeOpenApiDocumentTests(RuntimeOpenApiDocuments factory) => _factory = factory;

    private Task<JsonElement> DocumentAsync(string name) => _factory.ReadAsync(name);

    /// <summary>Schemas of the models that accept quoted numbers on purpose.</summary>
    private static readonly HashSet<string> QuotedNumberSchemas = typeof(Food).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<JsonNumberHandlingAttribute>()?.Handling
            .HasFlag(JsonNumberHandling.AllowReadingFromString) == true)
        .Select(t => $"$.components.schemas.{t.Name}.")
        .ToHashSet();

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task Only_a_model_that_accepts_quoted_numbers_types_a_number_as_a_string(string name)
    {
        var mixed = new List<string>();
        Walk(await DocumentAsync(name), "$", mixed);

        mixed.Where(path => !QuotedNumberSchemas.Any(path.StartsWith)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public void A_document_carries_every_shared_transformer_and_no_other(string name)
    {
        var shared = TransformersOf(new OpenApiOptions().AddSharedTransformers());

        shared.Should().HaveCount(9).And.OnlyHaveUniqueItems("each is named by the type it was added as");
        TransformersOf(_factory.Services.GetRequiredService<IOptionsMonitor<OpenApiOptions>>().Get(name))
            .Should().Equal(shared);
    }

    /// <summary>
    /// The transformers <paramref name="options"/> holds, in order, each named by the type it was added as, less the
    /// XML comment ones the framework's source generator adds to every document of a build that runs it. The lists are
    /// internal to Microsoft.AspNetCore.OpenApi, so this reads them by name and fails loudly if they move.
    /// </summary>
    private static List<string> TransformersOf(OpenApiOptions options) =>
    [
        .. new[] { "DocumentTransformers", "OperationTransformers", "SchemaTransformers" }
            .SelectMany(list => ((IEnumerable)Internal(options, list)).Cast<object>()
                .Select(AddedAs)
                .Where(type => !type.StartsWith("Microsoft.AspNetCore.OpenApi.Generated.", StringComparison.Ordinal))
                .Select(type => $"{list}: {type}")),
    ];

    private static object Internal(OpenApiOptions options, string name) =>
        typeof(OpenApiOptions).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(options)
        ?? typeof(OpenApiOptions).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(options)
        ?? throw new InvalidOperationException($"OpenApiOptions has no {name}.");

    private static string AddedAs(object transformer) =>
        transformer.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(field => field.FieldType == typeof(Type))
            .Select(field => ((Type)field.GetValue(transformer)!).FullName)
            .SingleOrDefault()
        ?? transformer.GetType().FullName!;

    [Fact]
    public async Task A_model_that_accepts_quoted_numbers_keeps_the_string_form()
    {
        var portion = (await DocumentAsync("nocturne"))
            .GetProperty("components").GetProperty("schemas").GetProperty("Food")
            .GetProperty("properties").GetProperty("portion");

        portion.GetProperty("type").EnumerateArray().Select(t => t.GetString())
            .Should().Contain(["number", "string"]);
    }

    private async Task<Dictionary<string, bool>> QueryParametersAsync(string name, string path) =>
        (await DocumentAsync(name)).GetProperty("paths").GetProperty(path).GetProperty("get").GetProperty("parameters")
            .EnumerateArray()
            .Where(parameter => parameter.GetProperty("in").GetString() == "query")
            .ToDictionary(
                parameter => parameter.GetProperty("name").GetString()!,
                parameter => parameter.TryGetProperty("required", out var required) && required.GetBoolean());

    [Fact]
    public async Task Preview_flag_rule_keeps_its_strings_required_and_its_optional_parameters_optional()
    {
        (await QueryParametersAsync("nocturne", "/api/v4/me/flag-rules/preview")).Should().BeEquivalentTo(
            new Dictionary<string, bool>
            {
                ["comparison"] = true,
                ["value"] = true,
                ["dataset"] = true,
                ["field"] = true,
                ["days"] = false,
                ["teamId"] = false,
            });
    }

    [Fact]
    public async Task A_non_nullable_string_query_parameter_with_no_default_is_required()
    {
        (await QueryParametersAsync("nocturne", "/api/v4/setup/validate-username"))
            .Should().Contain("username", true);
    }

    [Theory]
    [InlineData("/api/oauth/authorize", "client_id", "redirect_uri", "response_type", "scope")]
    [InlineData("/api/oauth/device-info", "user_code")]
    [InlineData("/api/oauth/client-info", "client_id")]
    public async Task An_OAuth_endpoint_marks_the_parameters_it_refuses_a_request_without(string path, params string[] required)
    {
        (await QueryParametersAsync("nocturne", path)).Where(parameter => parameter.Value).Select(parameter => parameter.Key)
            .Should().BeEquivalentTo(required);
    }

    [Fact]
    public async Task Every_OAuth_endpoint_that_reads_a_parameter_or_a_body_answers_400_with_an_OAuth_error()
    {
        var operations = (await DocumentAsync("nocturne")).GetProperty("paths").EnumerateObject()
            .Where(path => path.Name.StartsWith("/api/oauth/", StringComparison.Ordinal))
            .SelectMany(path => path.Value.EnumerateObject().Select(operation => (
                Name: $"{operation.Name.ToUpperInvariant()} {path.Name}",
                Reads: operation.Value.TryGetProperty("requestBody", out _) || operation.Value.TryGetProperty("parameters", out _),
                Body: BadRequestSchema(operation.Value))))
            .ToList();

        operations.Where(operation => operation.Reads).Should().HaveCountGreaterThan(10);
        operations.Where(operation => operation.Reads && operation.Body != "#/components/schemas/OAuthError").Should().BeEmpty();

        static string? BadRequestSchema(JsonElement operation) =>
            operation.GetProperty("responses").TryGetProperty("400", out var response)
            && response.TryGetProperty("content", out var content)
            && content.TryGetProperty("application/json", out var json)
            && json.GetProperty("schema").TryGetProperty("$ref", out var reference)
                ? reference.GetString()
                : null;
    }

    private static List<(string Name, List<string> Tags)> Groups(JsonElement document) =>
        document.GetProperty("x-tagGroups").EnumerateArray()
            .Select(group => (
                group.GetProperty("name").GetString()!,
                group.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()!).ToList()))
            .ToList();

    private static IEnumerable<string> Pages(JsonElement document) =>
        document.GetProperty("tags").EnumerateArray()
            .Select(tag => tag.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "")
            .Append(document.GetProperty("info").GetProperty("description").GetString() ?? "");

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task Every_sidebar_entry_has_a_page_and_a_group(string name)
    {
        var document = await DocumentAsync(name);
        var grouped = Groups(document).SelectMany(group => group.Tags).ToHashSet();
        var tags = document.GetProperty("tags").EnumerateArray().ToList();

        tags.Where(tag => !tag.TryGetProperty("description", out var description)
                || string.IsNullOrWhiteSpace(description.GetString()))
            .Select(tag => tag.GetProperty("name").GetString())
            .Should().BeEmpty("a controller needs a class <summary>, and a page needs a body");

        tags.Select(tag => tag.GetProperty("name").GetString())
            .Where(tag => tag is null || !grouped.Contains(tag))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task Every_operation_is_listed_under_its_controller(string name)
    {
        var document = await DocumentAsync(name);
        var declared = document.GetProperty("tags").EnumerateArray()
            .Select(tag => tag.GetProperty("name").GetString())
            .ToHashSet();

        var operations = document.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(operation => operation.Value.TryGetProperty("responses", out _))
            .Select(operation => operation.Value.GetProperty("tags").EnumerateArray()
                .Select(tag => tag.GetString()).ToList())
            .ToList();

        operations.Should().OnlyContain(tags => tags.Count == 1 && declared.Contains(tags[0]));
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task The_sidebar_is_the_declared_order_and_every_area_has_an_overview(string name)
    {
        var groups = Groups(await DocumentAsync(name));
        var declared = TagDescriptionDocumentTransformer.Sidebar[name];

        var environment = _factory.Services.GetRequiredService<IWebHostEnvironment>();
        var displayNames = TagDescriptionLoader.Load(environment)
            .Where(page => page.Document == name && page.DisplayName is not null)
            .ToDictionary(page => page.TagName, page => page.DisplayName!);

        groups.Select(group => group.Name).Should().Equal(
            declared.Select(entry => displayNames.GetValueOrDefault(entry.Group, entry.Group)),
            "a [Tags] area needs a place in TagDescriptionDocumentTransformer.Sidebar, and a controller needs a [Tags] area");

        var areas = declared.Where(entry => entry.Pages is null).Select(entry => entry.Group);
        var overviews = groups.Select(group => group.Tags[0]).ToHashSet();

        areas.Where(area => !overviews.Contains(TagDescriptionDocumentTransformer.OverviewTag(area)))
            .Should().BeEmpty("each area needs an overview page in docs/api-descriptions");
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task Every_page_on_disk_is_shown(string name)
    {
        var shown = (await DocumentAsync(name)).GetProperty("tags").EnumerateArray()
            .Select(tag => tag.GetProperty("name").GetString())
            .ToHashSet();

        var environment = _factory.Services.GetRequiredService<IWebHostEnvironment>();

        TagDescriptionLoader.Load(environment)
            .Where(page => page.Document == name)
            .Where(page => !shown.Contains(page.TagName)
                && !shown.Contains(TagDescriptionDocumentTransformer.OverviewTag(page.TagName)))
            .Select(page => page.TagName)
            .Should().BeEmpty("a page is a standalone entry of a Sidebar group or the overview of an area");
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task A_link_between_pages_names_a_tag_of_the_document(string name)
    {
        var document = await DocumentAsync(name);

        var anchors = document.GetProperty("tags").EnumerateArray()
            .Select(tag => ControllerDocs.Slug(tag.GetProperty("name").GetString()!))
            .ToHashSet();

        Pages(document)
            .SelectMany(page => Regex.Matches(page, @"\(#(?<document>[\w-]+)/tag/(?<tag>[^)\s]+)\)"))
            .Where(link => link.Groups["document"].Value != name || !anchors.Contains(link.Groups["tag"].Value))
            .Select(link => link.Value)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task A_path_named_in_a_page_is_a_path_of_the_api()
    {
        var documents = new[] { await DocumentAsync("nocturne"), await DocumentAsync("nightscout") };

        var paths = documents
            .SelectMany(document => document.GetProperty("paths").EnumerateObject())
            .Select(path => path.Name)
            .ToList();

        var named = documents.SelectMany(Pages)
            .SelectMany(page => Regex.Matches(page, @"(?<![\w.>])/(?:api|\.well-known)/[\w./{}-]*"))
            .Select(match => match.Value.TrimEnd('/', '.', '{'))
            .Distinct();

        named.Where(path => !paths.Any(real => real.Equals(path, StringComparison.OrdinalIgnoreCase)
                || real.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task A_page_carries_no_response_example(string name)
    {
        Pages(await DocumentAsync(name)).Should().NotContain(page => page.Contains("```json"),
            "a response shape comes from the schema of its operation");
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public async Task A_resources_block_names_a_sidebar_group(string name)
    {
        var document = await DocumentAsync(name);
        var groups = Groups(document).Select(group => group.Name).ToHashSet();

        Pages(document)
            .SelectMany(page => Regex.Matches(page, @"^```resources[ \t]*(?<group>[^\r\n]*)", RegexOptions.Multiline))
            .Select(block => block.Groups["group"].Value.Trim())
            .Where(group => !groups.Contains(group))
            .Should().BeEmpty();
    }

    [Fact]
    public void The_security_scheme_describes_every_scope_a_client_may_request()
    {
        SecuritySchemeDefinitions.OAuth2Scopes.Keys.Should().BeEquivalentTo(Nocturne.Core.Models.Authorization.Scope.ValidRequestScopes);
        SecuritySchemeDefinitions.OAuth2Scopes.Values.Should().NotContain(description => string.IsNullOrWhiteSpace(description));
    }

    [Fact]
    public async Task The_introduction_gives_the_sidebar_its_headings()
    {
        var introduction = (await DocumentAsync("nocturne"))
            .GetProperty("info").GetProperty("description").GetString();

        introduction.Should().Contain("## Quick start").And.Contain("## Conventions");
    }

    [Fact]
    public async Task An_operation_publishes_its_summary_and_not_its_remarks()
    {
        var operation = (await DocumentAsync("nocturne"))
            .GetProperty("paths").GetProperty("/api/v4/Activity").GetProperty("get");

        operation.GetProperty("summary").GetString().Should().Be("Get activities");
        operation.GetProperty("description").GetString().Should()
            .StartWith("Get activity records with pagination")
            .And.NotContain("ActivityReadScopeGuard")
            .And.NotContain("ClampMergedPage");
    }

    [Fact]
    public async Task Paging_parameters_are_integers()
    {
        var parameters = (await DocumentAsync("nocturne"))
            .GetProperty("paths").GetProperty("/api/v4/Activity").GetProperty("get")
            .GetProperty("parameters").EnumerateArray()
            .ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("schema"));

        foreach (var name in new[] { "limit", "offset" })
        {
            parameters[name].GetProperty("type").GetString().Should().Be("integer");
            parameters[name].TryGetProperty("pattern", out _).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("/api/oauth/device-info", "get")]
    [InlineData("/api/oauth/client-info", "get")]
    [InlineData("/api/oauth/grants/{grantId}", "delete")]
    [InlineData("/api/oauth/grants/{grantId}", "patch")]
    public async Task An_OAuth_endpoint_that_finds_nothing_answers_404_with_an_OAuth_error(string path, string method)
    {
        var responses = (await DocumentAsync("nocturne"))
            .GetProperty("paths").GetProperty(path).GetProperty(method).GetProperty("responses");

        responses.EnumerateObject().Select(response => response.Name).Should().Contain("404");
        responses.GetProperty("404").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("$ref").GetString().Should().Be("#/components/schemas/OAuthError");
    }

    private static void Walk(JsonElement element, string path, List<string> mixed)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array)
                {
                    var types = type.EnumerateArray().Select(t => t.GetString()).ToHashSet();
                    if (types.Contains("string") && (types.Contains("integer") || types.Contains("number")))
                        mixed.Add(path);
                }

                foreach (var property in element.EnumerateObject())
                    Walk(property.Value, $"{path}.{property.Name}", mixed);
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                    Walk(item, $"{path}[{i++}]", mixed);
                break;
        }
    }
}

public sealed class NumericSchemaTransformerTests
{
    [Theory]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.String, JsonSchemaType.Integer)]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.String, JsonSchemaType.Number)]
    [InlineData(
        JsonSchemaType.Integer | JsonSchemaType.String | JsonSchemaType.Null,
        JsonSchemaType.Integer | JsonSchemaType.Null)]
    public void A_number_readable_from_a_string_is_published_as_a_number(
        JsonSchemaType generated, JsonSchemaType published)
    {
        var schema = new OpenApiSchema { Type = generated, Pattern = @"^-?(?:0|[1-9]\d*)$" };

        NumericSchemaTransformer.Collapse(schema);

        schema.Type.Should().Be(published);
        schema.Pattern.Should().BeNull();
    }

    [Theory]
    [InlineData(JsonSchemaType.String)]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null)]
    public void A_string_keeps_its_pattern(JsonSchemaType type)
    {
        var schema = new OpenApiSchema { Type = type, Pattern = "^[a-z]+$" };

        NumericSchemaTransformer.Collapse(schema);

        schema.Type.Should().Be(type);
        schema.Pattern.Should().Be("^[a-z]+$");
    }
}
