using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.API.OpenApi;
using Nocturne.Core.Models.Authorization;
using NSwag;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// The web build turns <c>x-known-oauth-clients</c> into the constant the docs read, so the extension
/// must carry every known client as the API holds it.
/// </summary>
public class KnownOAuthClientsDocumentProcessorTests
{
    private static JsonElement Extension()
    {
        var document = new OpenApiDocument();
        new KnownOAuthClientsDocumentProcessor().Process(
            new DocumentProcessorContext(document, [], [], null!, null!, null!));
        return JsonDocument.Parse(document.ToJson()).RootElement.GetProperty("x-known-oauth-clients");
    }

    [Fact]
    public void The_document_lists_every_known_client_with_its_typical_scopes()
    {
        var published = Extension().EnumerateArray()
            .Select(c => (
                c.GetProperty("softwareId").GetString(),
                c.GetProperty("displayName").GetString(),
                Scopes: c.GetProperty("typicalScopes").EnumerateArray().Select(s => s.GetString()).ToList()))
            .ToList();

        published.Should().HaveCount(KnownOAuthClients.Entries.Count);
        foreach (var entry in KnownOAuthClients.Entries)
        {
            published.Should().Contain(p =>
                p.Item1 == entry.SoftwareId && p.Item2 == entry.DisplayName && p.Scopes.SequenceEqual(entry.TypicalScopes));
        }
    }

    [Fact]
    public void The_build_time_document_carries_the_extension()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        NSwagDocumentConfiguration.Configure(settings, Mock.Of<IActionDescriptorCollectionProvider>());

        settings.DocumentProcessors.Should().Contain(processor => processor is KnownOAuthClientsDocumentProcessor);
    }
}
