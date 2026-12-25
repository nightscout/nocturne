using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.API.Authorization;
using Nocturne.API.OpenApi;
using Nocturne.Core.Models.Authorization;
using NSwag;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// The web build turns <c>x-scope-rules</c> into the constants every permission view reads, so the extension must
/// carry the rules as the API holds them.
/// </summary>
public class ScopeRulesDocumentProcessorTests
{
    private static JsonElement Extension()
    {
        var document = new OpenApiDocument();
        new ScopeRulesDocumentProcessor().Process(
            new DocumentProcessorContext(document, [], [], null!, null!, null!));
        return JsonDocument.Parse(document.ToJson()).RootElement.GetProperty("x-scope-rules");
    }

    private static List<string> Strings(JsonElement array) =>
        array.EnumerateArray().Select(value => value.GetString()!).ToList();

    [Fact]
    public void The_document_lists_what_each_scope_covers()
    {
        var published = Extension().GetProperty("coverage").EnumerateArray()
            .ToDictionary(rule => rule.GetProperty("scope").GetString()!, rule => Strings(rule.GetProperty("covers")));

        published.Values.Should().OnlyContain(covers => covers.Count > 0);
        foreach (var scope in Scope.MemberGrantableScopes)
        {
            published.GetValueOrDefault(scope, []).Should().BeEquivalentTo(Scope.CoveredBy(scope), scope);
        }
    }

    [Fact]
    public void The_document_lists_the_scopes_that_open_the_chart() =>
        Strings(Extension().GetProperty("chartScopes")).Should().BeEquivalentTo(ChartDataReadScopeGuard.AdmissionScopes);

    [Fact]
    public void The_build_time_document_carries_the_extension()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        NSwagDocumentConfiguration.Configure(settings, Mock.Of<IActionDescriptorCollectionProvider>());

        settings.DocumentProcessors.Should().Contain(processor => processor is ScopeRulesDocumentProcessor);
    }
}
