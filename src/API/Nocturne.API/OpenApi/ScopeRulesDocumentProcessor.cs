using Nocturne.API.Authorization;
using Nocturne.Core.Models.Authorization;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Adds <c>x-scope-rules</c> to the NSwag document: what each scope covers (<see cref="Scope.CoveredBy"/>) and the
/// scopes that open the dashboard chart. The web build turns them into constants, so the web app decides what to
/// offer by the API's own rules, for a viewer who is signed out too.
/// </summary>
public sealed class ScopeRulesDocumentProcessor : IDocumentProcessor
{
    public const string ExtensionName = "x-scope-rules";

    public void Process(DocumentProcessorContext context)
    {
        context.Document.ExtensionData ??= new Dictionary<string, object?>();
        context.Document.ExtensionData[ExtensionName] = new Dictionary<string, object>
        {
            ["coverage"] = Scope.MemberGrantableScopes
                .Select(scope => (scope, covers: Scope.CoveredBy(scope)))
                .Where(rule => rule.covers.Count > 0)
                .Select(rule => new Dictionary<string, object> { ["scope"] = rule.scope, ["covers"] = rule.covers })
                .ToList(),
            ["chartScopes"] = ChartDataReadScopeGuard.AdmissionScopes,
        };
    }
}
