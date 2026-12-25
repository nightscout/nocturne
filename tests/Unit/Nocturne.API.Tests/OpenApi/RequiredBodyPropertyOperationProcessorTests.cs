using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nocturne.API.OpenApi;
using NSwag.Generation;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// The NSwag document requires each body property the JSON reader refuses a body without. The clients are generated
/// from it, so one it leaves optional compiles where it is left out, and the API answers 400.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RequiredBodyPropertyOperationProcessorTests
{
    [Fact]
    public async Task ThePublishedDocument_RequiresEachBodyPropertyTheReaderRequires()
    {
        using var host = await HostAsync(services => { });
        var document = await host.Services.GetRequiredService<IOpenApiDocumentGenerator>().GenerateAsync("nocturne");

        // The reader itself says what it requires, so a new way to require a property is covered too.
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var required = BodyTypes(host.Services)
            .SelectMany(type => wire.GetTypeInfo(type).Properties.Where(p => p.IsRequired).Select(p => (Type: type.Name, p.Name)))
            .ToList();

        required.Should().Contain(("SetSetupHubItemStateRequest", "state"), "it has the attribute")
            .And.Contain(("EditTeamAccessRequest", "roleIds"), "it has the modifier")
            .And.Contain(("CreateBasalInjectionRequest", "units"), "its action is a generic base controller's");
        required.Where(r => !document.Definitions[r.Type].ActualProperties[r.Name].IsRequired).Should().BeEmpty();
    }

    [Fact]
    public async Task ABodysNestedInheritedAndRenamedPropertiesAreRequired_AndAResponsesAreNot()
    {
        using var host = await HostAsync(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(BodyProbeController).Assembly);
            services.AddOpenApiDocument(settings =>
            {
                settings.DocumentName = "probe";
                settings.AddOperationFilter(operation => operation.ControllerType == typeof(BodyProbeController));
                settings.OperationProcessors.Add(new RequiredBodyPropertyOperationProcessor());
            });
        });
        var document = await host.Services.GetRequiredService<IOpenApiDocumentGenerator>().GenerateAsync("probe");

        string[] Required(string type) =>
            [.. document.Definitions[type].AllOf.Append(document.Definitions[type]).Where(part => !part.HasReference)
                .SelectMany(part => part.RequiredProperties)];
        Required(nameof(BodyProbeBase)).Should().Equal("inherited");
        Required(nameof(BodyProbe)).Should().BeEquivalentTo("on_the_wire", "modified");
        Required(nameof(BodyProbeItem)).Should().Equal("amount");
        Required(nameof(AnswerProbe)).Should().BeEmpty();
    }

    private static Task<IHost> HostAsync(Action<IServiceCollection> configure) => new HostBuilder()
        .ConfigureWebHost(web => web
            .UseTestServer()
            .UseStartup<NSwagStartup>()
            .ConfigureServices(configure))
        .StartAsync();

    /// <summary>Every type of ours an action of the document takes as its body, or that one holds.</summary>
    private static IReadOnlySet<Type> BodyTypes(IServiceProvider services)
    {
        var found = new HashSet<Type>();
        var pending = new Queue<Type>(services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Where(ApiDocumentMembership.InNocturneDocument)
            .SelectMany(action => action.ParameterDescriptions)
            .Where(parameter => parameter.Source == BindingSource.Body)
            .Select(parameter => parameter.Type));

        while (pending.TryDequeue(out var type))
        {
            foreach (var argument in type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments())
                pending.Enqueue(argument);
            if (type.IsEnum || type.IsGenericType
                || type.Namespace?.StartsWith("Nocturne.", StringComparison.Ordinal) != true
                || !found.Add(type))
                continue;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                pending.Enqueue(property.PropertyType);
        }

        return found;
    }
}

[ApiController]
[Route("body-probe")]
public sealed class BodyProbeController : ControllerBase
{
    [HttpPost]
    public ActionResult<AnswerProbe> Post([FromBody] BodyProbe body) => new AnswerProbe { Told = body.Modified };
}

public class BodyProbeBase
{
    [JsonRequired]
    public int Inherited { get; set; }
}

public sealed class BodyProbe : BodyProbeBase
{
    [JsonRequired]
    [JsonPropertyName("on_the_wire")]
    public int Renamed { get; set; }

    public required string Modified { get; set; }

    public string? LeftOut { get; set; }

    public List<BodyProbeItem> Items { get; set; } = [];
}

public sealed class BodyProbeItem
{
    [JsonRequired]
    public double Amount { get; set; }
}

public sealed class AnswerProbe
{
    public required string Told { get; set; }
}
