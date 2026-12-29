using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.Services;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Adds <c>x-data-sources</c> to the NSwag document: every connector and every uploader app. The web
/// build turns it into constants, so the setup guide in the docs names each one, and has an entry for it,
/// from the lists the API holds.
/// </summary>
public sealed class DataSourcesDocumentProcessor : IDocumentProcessor
{
    public const string ExtensionName = "x-data-sources";

    public void Process(DocumentProcessorContext context)
    {
        context.Document.ExtensionData ??= new Dictionary<string, object?>();
        context.Document.ExtensionData[ExtensionName] = new Dictionary<string, object>
        {
            ["connectors"] = ConnectorMetadataService.GetAll()
                .Select(connector => ConnectorMetadataService.GetRegistrationByConnectorId(connector.ConnectorId)!)
                .OrderBy(registration => registration.ConnectorId, StringComparer.Ordinal)
                .Select(Connector)
                .ToList(),
            ["uploaders"] = DataSourceService.UploaderApps().Select(Uploader).ToList(),
        };
    }

    private static Dictionary<string, object> Connector(ConnectorRegistrationAttribute registration) => new()
    {
        ["id"] = registration.ConnectorId,
        ["name"] = registration.DisplayName,
        ["dataTypes"] = registration.SupportedDataTypes.Select(type => type.ToString()).ToList(),
        ["activeThresholdMinutes"] = registration.DefaultActiveThresholdMinutes,
    };

    private static Dictionary<string, object> Uploader(UploaderApp app) => new()
    {
        ["id"] = app.Id,
        ["name"] = app.Name,
        ["platform"] = app.Platform.ToString(),
        ["category"] = app.Category.ToString(),
        ["url"] = app.Url ?? string.Empty,
    };
}
