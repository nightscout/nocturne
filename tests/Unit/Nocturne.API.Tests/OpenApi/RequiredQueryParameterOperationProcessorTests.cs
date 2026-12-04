using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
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
/// A query parameter is required in the NSwag document exactly when MVC answers 400 for its
/// absence, so the generated client cannot omit what the API refuses.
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
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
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

    [Fact]
    public async Task ThePublishedDocument_RequiresTheStringsOfPreviewFlagRuleAndLeavesTheOptionalOnesOptional()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        NSwagDocumentConfiguration.Configure(settings);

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
    public async Task ADefaultANullableAnnotationOrACollectionStaysOptional()
    {
        var parameters = await ProbeParametersAsync();

        parameters.Where(parameter => !parameter.Value).Select(parameter => parameter.Key)
            .Should().BeEquivalentTo(["nullableString", "stringWithDefault", "intWithDefault", "nullableInt", "collection", "requiredCollection", "ModelString"]);
    }

    [Fact]
    public async Task EveryParameterTheDocumentRequiresIsRefusedWhenMissingAndNoOtherIs()
    {
        var parameters = await ProbeParametersAsync();
        var client = _host.GetTestClient();

        var mismatches = new List<string>();
        foreach (var (name, required) in parameters)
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
        [FromQuery] string[] collection,
        [FromQuery, Required] string[] requiredCollection,
        [FromQuery(Name = "renamed")] string renamedRequiredString,
        [FromQuery] QueryProbeModel model,
        [FromQuery] string stringWithDefault = "a",
        [FromQuery] int intWithDefault = 1) =>
        Ok();
}

public sealed class QueryProbeModel
{
    public string ModelString { get; set; } = "";
}
