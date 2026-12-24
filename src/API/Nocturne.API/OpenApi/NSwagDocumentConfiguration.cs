using System.Text.Json;
using NJsonSchema;
using NJsonSchema.Generation.TypeMappers;
using Nocturne.Core.Models;
using NSwag.Generation.AspNetCore;
using OpenApi.Remote.Processors;

namespace Nocturne.API.OpenApi;

/// <summary>
/// The build-time "nocturne" NSwag document, which feeds the TypeScript client and the published
/// SDK specs. NSwag boots the app through <c>NSwagStartup</c> rather than the application host, so
/// this is the only configuration site the generated spec ever sees.
/// </summary>
public static class NSwagDocumentConfiguration
{
    public static void Configure(AspNetCoreOpenApiDocumentGeneratorSettings settings)
    {
        settings.DocumentName = "nocturne";
        settings.Title = "Nocturne API";
        settings.Version = "0.0.1";
        settings.Description =
            "Modern C# rewrite of the Nightscout API. v1-v3 are 1:1 compatible with the legacy "
            + "JavaScript implementation; v4 is new.";

        settings.AddOperationFilter(context =>
            ApiDocumentMembership.InNocturneDocument(context.ControllerType.Namespace ?? string.Empty));

        // On the wire a JsonDocument is the JSON it holds, as a JsonElement is. Described by its
        // .NET members instead, it becomes a model of { isDisposable, rootElement } that generated
        // clients send in place of the caller's object, so a connector's settings arrive empty.
        settings.SchemaSettings.TypeMappers.Add(new PrimitiveTypeMapper(typeof(JsonDocument), _ => { }));

        // Its converter reads a string or an object of strings, which its .NET members do not show.
        settings.SchemaSettings.TypeMappers.Add(new PrimitiveTypeMapper(typeof(LocalizedText), schema =>
        {
            schema.OneOf.Add(new JsonSchema { Type = JsonObjectType.String });
            schema.OneOf.Add(new JsonSchema
            {
                Type = JsonObjectType.Object,
                AdditionalPropertiesSchema = new JsonSchema { Type = JsonObjectType.String },
            });
        }));

        settings.OperationProcessors.Add(new RemoteFunctionOperationProcessor());
        settings.OperationProcessors.Add(new ConsumesContentTypeOperationProcessor());
        settings.OperationProcessors.Add(new RequiredQueryParameterOperationProcessor());
        settings.OperationProcessors.Add(new RequiredBodyPropertyOperationProcessor());
        settings.OperationProcessors.Add(new ControllerNameTagOperationProcessor());
        settings.OperationProcessors.Add(new SummaryToDescriptionOperationProcessor());
        settings.DocumentProcessors.Add(new SecuritySchemeDocumentProcessor());
        settings.DocumentProcessors.Add(new KnownOAuthClientsDocumentProcessor());
        settings.OperationProcessors.Add(new SecurityRequirementOperationProcessor());
    }
}
