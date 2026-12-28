using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using NJsonSchema;
using Nocturne.API.OpenApi;
using NSwag.Generation.AspNetCore;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// The NSwag document feeds the published SDK specs, so its metadata is user-visible: NSwag's
/// defaults ship as "My Title" / "1.0.0" in every generated SDK unless this document sets them.
/// </summary>
public class NSwagDocumentConfigurationTests
{
    private static AspNetCoreOpenApiDocumentGeneratorSettings ConfiguredSettings()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        NSwagDocumentConfiguration.Configure(settings, Mock.Of<IActionDescriptorCollectionProvider>());
        return settings;
    }

    [Fact]
    public void Document_PublishesTheNocturneTitleVersionAndDescription()
    {
        var settings = ConfiguredSettings();

        settings.DocumentName.Should().Be("nocturne");
        settings.Title.Should().Be("Nocturne API");
        settings.Version.Should().Be("0.0.1");
        settings.Description.Should()
            .Be(
                "Modern C# rewrite of the Nightscout API. v1-v3 are 1:1 compatible with the legacy "
                + "JavaScript implementation; v4 is new."
            );
    }

    [Fact]
    public void Document_HumanizesXmlSummaries()
    {
        ConfiguredSettings().OperationProcessors
            .Should().Contain(processor => processor is SummaryToDescriptionOperationProcessor);
    }

    [Fact]
    public void Document_DescribesAJsonDocumentAsAnyJson()
    {
        var schema = JsonSchema.FromType<HoldsJsonDocument>(ConfiguredSettings().SchemaSettings);

        var property = schema.ActualProperties[nameof(HoldsJsonDocument.Settings)].ActualSchema;
        property.Type.Should().Be(JsonObjectType.None);
        property.ActualProperties.Should().BeEmpty();
        schema.Definitions.Keys.Should().NotContain(nameof(JsonDocument));
    }

    private sealed class HoldsJsonDocument
    {
        public JsonDocument Settings { get; set; } = JsonDocument.Parse("{}");
    }
}
