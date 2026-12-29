using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.API.OpenApi;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Services;
using NSwag;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// The setup guide of the docs has an entry for each connector and uploader in <c>x-data-sources</c>, so
/// the extension must carry all of them as the API holds them.
/// </summary>
public class DataSourcesDocumentProcessorTests
{
    private static JsonElement Extension(string list)
    {
        var document = new OpenApiDocument();
        new DataSourcesDocumentProcessor().Process(
            new DocumentProcessorContext(document, [], [], null!, null!, null!));
        return JsonDocument.Parse(document.ToJson()).RootElement.GetProperty("x-data-sources").GetProperty(list);
    }

    [Fact]
    public void The_document_lists_every_connector_with_what_it_reads()
    {
        var published = Extension("connectors").EnumerateArray()
            .Select(c => (
                Id: c.GetProperty("id").GetString(),
                Name: c.GetProperty("name").GetString(),
                Types: string.Join(',', c.GetProperty("dataTypes").EnumerateArray().Select(t => t.GetString())),
                Minutes: c.GetProperty("activeThresholdMinutes").GetInt32()))
            .ToList();

        var held = ConnectorMetadataService.GetAll()
            .Select(c => ConnectorMetadataService.GetRegistrationByConnectorId(c.ConnectorId)!)
            .Select(r => (
                Id: (string?)r.ConnectorId,
                Name: (string?)r.DisplayName,
                Types: string.Join(',', r.SupportedDataTypes),
                Minutes: r.DefaultActiveThresholdMinutes));

        published.Should().Contain(c => c.Id == "dexcom" && c.Types == "Glucose" && c.Minutes == 15);
        published.Should().BeEquivalentTo(held);
    }

    [Fact]
    public void The_document_lists_every_uploader_app()
    {
        var published = Extension("uploaders").EnumerateArray()
            .Select(u => (
                Id: u.GetProperty("id").GetString(),
                Name: u.GetProperty("name").GetString(),
                Platform: u.GetProperty("platform").GetString(),
                Category: u.GetProperty("category").GetString(),
                Url: u.GetProperty("url").GetString()))
            .ToList();

        published.Should().Contain(u => u.Id == "xdrip" && u.Name == "xDrip+" && u.Platform == "Android");
        published.Should().BeEquivalentTo(DataSourceService.UploaderApps().Select(a => (
            Id: (string?)a.Id,
            Name: (string?)a.Name,
            Platform: (string?)a.Platform.ToString(),
            Category: (string?)a.Category.ToString(),
            Url: (string?)(a.Url ?? string.Empty))));
    }

    [Fact]
    public void The_build_time_document_carries_the_extension()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        NSwagDocumentConfiguration.Configure(settings, Mock.Of<IActionDescriptorCollectionProvider>());

        settings.DocumentProcessors.Should().Contain(processor => processor is DataSourcesDocumentProcessor);
    }
}
