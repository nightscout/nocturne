using Nocturne.Core.Models.Authorization;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Adds <c>x-known-oauth-clients</c> to the NSwag document: each <see cref="KnownOAuthClients.Entries"/>
/// entry's software id, name and typical scopes. The web build turns it into a constant, so the docs list
/// what a client asks for from the one list the API holds.
/// </summary>
public sealed class KnownOAuthClientsDocumentProcessor : IDocumentProcessor
{
    public const string ExtensionName = "x-known-oauth-clients";

    public void Process(DocumentProcessorContext context)
    {
        context.Document.ExtensionData ??= new Dictionary<string, object?>();
        context.Document.ExtensionData[ExtensionName] = KnownOAuthClients.Entries
            .Select(entry => new Dictionary<string, object>
            {
                ["softwareId"] = entry.SoftwareId,
                ["displayName"] = entry.DisplayName,
                ["typicalScopes"] = entry.TypicalScopes,
            })
            .ToList();
    }
}
