using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.OpenApi;
using NSwag;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// A query parameter is required in the NSwag document and in the runtime documents exactly when
/// MVC answers 400 for its absence, so a client neither omits what the API refuses nor is told to
/// send what it accepts without.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RequiredQueryParameterOperationProcessorTests : IAsyncLifetime
{
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.Configure<RouteOptions>(o => o.SuppressCheckForUnhandledSecurityMetadata = true);
                    services.AddOpenApi("probe", options =>
                        options.AddOperationTransformer<RequiredQueryParameterOperationTransformer>());
                    services.AddControllers(options => options.AddNocturneBindingConventions())
                        .ConfigureApplicationPartManager(manager =>
                        {
                            manager.ApplicationParts.Clear();
                            manager.ApplicationParts.Add(new AssemblyPart(typeof(FlagRulesController).Assembly));
                            manager.ApplicationParts.Add(new AssemblyPart(typeof(QueryProbeController).Assembly));
                            manager.FeatureProviders.Add(new OnlyTheseControllers());
                        });
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapControllers();
                        endpoints.MapOpenApi();
                    });
                });
            })
            .StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<IReadOnlyDictionary<string, bool>> QueryParametersOfAsync(
        AspNetCoreOpenApiDocumentGeneratorSettings settings, string path)
    {
        var document = await new AspNetCoreOpenApiDocumentGenerator(settings).GenerateAsync(_host.Services);
        return document.Paths[path][OpenApiOperationMethod.Get].ActualParameters
            .Where(parameter => parameter.Kind == OpenApiParameterKind.Query)
            .ToDictionary(parameter => parameter.Name, parameter => parameter.IsRequired);
    }

    private Task<IReadOnlyDictionary<string, bool>> ProbeParametersAsync()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        settings.OperationProcessors.Add(new RequiredQueryParameterOperationProcessor());
        return QueryParametersOfAsync(settings, "/probe");
    }

    private async Task<IReadOnlyDictionary<string, bool>> RuntimeProbeParametersAsync()
    {
        var response = await _host.GetTestClient().GetAsync("/openapi/probe.json");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("paths").GetProperty("/probe").GetProperty("get").GetProperty("parameters")
            .EnumerateArray()
            .Where(parameter => parameter.GetProperty("in").GetString() == "query")
            .ToDictionary(
                parameter => parameter.GetProperty("name").GetString()!,
                parameter => parameter.TryGetProperty("required", out var required) && required.GetBoolean());
    }

    private Task<IReadOnlyDictionary<string, bool>> DocumentParametersAsync(string document) =>
        document == "runtime" ? RuntimeProbeParametersAsync() : ProbeParametersAsync();

    private static readonly Dictionary<string, bool> ProbeRequirements = new()
    {
        ["explicitlyRequiredString"] = true,
        ["impliedRequiredString"] = true,
        ["bindRequiredString"] = true,
        ["implicitlyRequiredInt"] = true,
        ["requiredNullableInt"] = true,
        ["renamed"] = true,
        ["requiredIntWithDefault"] = true,
        ["BindRequiredModelString"] = true,
        ["nullableString"] = false,
        ["nullableInt"] = false,
        ["collection"] = false,
        ["requiredCollection"] = false,
        ["stringWithDefault"] = false,
        ["intWithDefault"] = false,
        ["inferredInt"] = false,
    };

    [Fact]
    public async Task ThePublishedDocument_RequiresTheStringsOfPreviewFlagRuleAndLeavesTheOptionalOnesOptional()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        NSwagDocumentConfiguration.Configure(
            settings,
            Mock.Of<IActionDescriptorCollectionProvider>(actions => actions.ActionDescriptors == new ActionDescriptorCollection(Array.Empty<Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor>(), 1)));

        var parameters = await QueryParametersOfAsync(settings, "/api/v4/me/flag-rules/preview");

        parameters.Should().BeEquivalentTo(new Dictionary<string, bool>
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
    public void ThePredicate_RequiresWhatMvcRefusesAndNotADefaultANullableOrACollection()
    {
        var probe = _host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Single(description => description.RelativePath == "probe");

        RequiredQueryParameterOperationProcessor.QueryRequirements(probe).Should().BeEquivalentTo(ProbeRequirements);
    }

    [Theory]
    [InlineData("nswag")]
    [InlineData("runtime")]
    public async Task TheDocumentRequiresWhatThePredicateRequires(string document)
    {
        var parameters = await DocumentParametersAsync(document);

        parameters.Keys.Except(ProbeRequirements.Keys).Should().BeEquivalentTo(["ModelString", "RequiredModelString"]);
        parameters.Where(parameter => ProbeRequirements.ContainsKey(parameter.Key)).Should().BeEquivalentTo(ProbeRequirements);
    }

    [Theory]
    [InlineData("nswag")]
    [InlineData("runtime")]
    public async Task EveryParameterThePredicateDecidesIsRefusedWhenMissingExactlyWhenTheDocumentRequiresIt(string document)
    {
        var parameters = await DocumentParametersAsync(document);
        var client = _host.GetTestClient();

        var mismatches = new List<string>();
        foreach (var (name, required) in parameters.Where(parameter => ProbeRequirements.ContainsKey(parameter.Key)))
        {
            var query = string.Join("&", parameters.Keys.Where(other => other != name).Select(other => $"{other}=1"));
            var response = await client.GetAsync($"/probe?{query}");
            if ((response.StatusCode == HttpStatusCode.BadRequest) != required)
                mismatches.Add($"{name}: document required={required}, status {(int)response.StatusCode}");
        }

        mismatches.Should().BeEmpty();
    }

    [Fact]
    public void AContextWithoutAnApiDescription_KeepsTheOperationAndItsParameters()
    {
        var parameter = new OpenApiParameter { Name = "x", Kind = OpenApiParameterKind.Query };
        var description = new OpenApiOperationDescription
        {
            Operation = new OpenApiOperation { Parameters = { parameter } },
        };
        var context = new OperationProcessorContext(
            new OpenApiDocument(), description, typeof(object), typeof(object).GetMethod(nameof(ToString))!,
            null!, null!, null!, []);

        new RequiredQueryParameterOperationProcessor().Process(context).Should().BeTrue("false drops the operation");
        parameter.IsRequired.Should().BeFalse();
    }

    private sealed class OnlyTheseControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(FlagRulesController).GetTypeInfo());
            feature.Controllers.Add(typeof(QueryProbeController).GetTypeInfo());
        }
    }
}

[ApiController]
[Route("probe")]
public sealed class QueryProbeController : ControllerBase
{
    [HttpGet]
    public IActionResult Get(
        [FromQuery, Required] string explicitlyRequiredString,
        [FromQuery] string impliedRequiredString,
        [FromQuery, BindRequired] string bindRequiredString,
        [FromQuery] int implicitlyRequiredInt,
        [FromQuery, Required] int? requiredNullableInt,
        [FromQuery] string? nullableString,
        [FromQuery] int? nullableInt,
        int inferredInt,
        [FromQuery] string[] collection,
        [FromQuery, Required] string[] requiredCollection,
        [FromQuery(Name = "renamed")] string renamedRequiredString,
        [FromQuery] QueryProbeModel model,
        [FromQuery] string stringWithDefault = "a",
        [FromQuery] int intWithDefault = 1,
        [FromQuery, Required] int requiredIntWithDefault = 1) =>
        Ok();
}

public sealed class QueryProbeModel
{
    public string ModelString { get; set; } = "";

    [Required]
    public string? RequiredModelString { get; set; }

    [BindRequired]
    public string? BindRequiredModelString { get; set; }
}
