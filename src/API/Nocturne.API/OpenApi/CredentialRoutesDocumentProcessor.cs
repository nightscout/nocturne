using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing.Patterns;
using Nocturne.API.Configuration;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Adds <c>x-credential-routes</c> to the NSwag document: where a request's address holds a credential.
/// The web build turns it into constants, so the web server's telemetry redacts what
/// <see cref="CredentialPathRedactor"/> does.
/// </summary>
/// <remarks>
/// The routes come from every action and not from the document's own, which leave out the
/// Nightscout API although the web server forwards calls to it.
/// </remarks>
public sealed class CredentialRoutesDocumentProcessor(IActionDescriptorCollectionProvider actions) : IDocumentProcessor
{
    public const string ExtensionName = "x-credential-routes";

    public void Process(DocumentProcessorContext context)
    {
        context.Document.ExtensionData ??= new Dictionary<string, object?>();
        context.Document.ExtensionData[ExtensionName] = new Dictionary<string, object>
        {
            ["routes"] = CredentialPages.Routes
                .Concat(CredentialRoute.From(actions.ActionDescriptors.Items
                    .OfType<ControllerActionDescriptor>()
                    .Where(action => action.AttributeRouteInfo?.Template is not null)
                    .Select(action => (
                        RoutePatternFactory.Parse(action.AttributeRouteInfo!.Template!),
                        (System.Reflection.MethodInfo?)action.MethodInfo))))
                .DistinctBy(route => route.Prefix, StringComparer.OrdinalIgnoreCase)
                // A path below two of them holds the credentials of the longer one.
                .OrderByDescending(route => route.PrefixLength)
                .ThenBy(route => route.Prefix, StringComparer.Ordinal)
                .Select(route => new Dictionary<string, object> { ["path"] = route.Prefix, ["except"] = route.Except })
                .ToList(),
            ["queryParameters"] = CredentialPathRedactor.CredentialQueryParameters,
            ["returnAddressParameters"] = CredentialPathRedactor.ReturnAddressParameters,
        };
    }
}
