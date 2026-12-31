using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.OpenApi;
using Nocturne.API.Services.Telemetry;
using Nocturne.API.Tests.Infrastructure;
using NSwag;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// The web server redacts from its telemetry what <c>x-credential-routes</c> lists and nothing else, so
/// a credential route missing there is a credential in its spans.
/// </summary>
[Trait("Category", "Unit")]
public partial class CredentialRoutesDocumentProcessorTests(AuthenticationTestFactory factory)
    : IClassFixture<AuthenticationTestFactory>
{
    private static JsonElement Extension(IActionDescriptorCollectionProvider actions)
    {
        var document = new OpenApiDocument();
        new CredentialRoutesDocumentProcessor(actions).Process(
            new DocumentProcessorContext(document, [], [], null!, null!, null!));
        return JsonDocument.Parse(document.ToJson()).RootElement.GetProperty("x-credential-routes");
    }

    private static List<(string Path, string[] Except)> Routes(JsonElement extension) =>
        [.. extension.GetProperty("routes").EnumerateArray().Select(route => (
            route.GetProperty("path").GetString()!,
            route.GetProperty("except").EnumerateArray().Select(literal => literal.GetString()!).ToArray()))];

    private static IActionDescriptorCollectionProvider Actions(params (string Template, string Method)[] actions) =>
        Mock.Of<IActionDescriptorCollectionProvider>(provider => provider.ActionDescriptors
            == new ActionDescriptorCollection(
                actions.Select(action => new ControllerActionDescriptor
                {
                    AttributeRouteInfo = new AttributeRouteInfo { Template = action.Template },
                    MethodInfo = typeof(Sample).GetMethod(action.Method)!,
                }).ToArray(),
                1));

    private static class Sample
    {
        public static void Marked([CredentialRouteValue] string token, string group) => _ = (token, group);

        public static void Two([CredentialRouteValue] string token, [CredentialRouteValue] string proof) => _ = (token, proof);

        public static void Plain(string id) => _ = id;
    }

    [Fact]
    public void Every_marked_route_the_api_serves_is_listed_the_nightscout_ones_too()
    {
        var listed = Routes(Extension(factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>()))
            .Select(route => route.Path)
            .ToList();

        var marked = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.MethodInfo.GetParameters() ?? [])
                .Where(parameter => parameter.IsDefined(typeof(CredentialRouteValueAttribute), false))
                .Select(parameter =>
                {
                    var template = Constraint().Replace("/" + endpoint.RoutePattern.RawText!.TrimStart('/'), "");
                    var credential = $"{{{parameter.Name}}}";
                    return template[..(template.IndexOf(credential, StringComparison.Ordinal) + credential.Length)];
                }))
            .Distinct()
            .ToList();

        marked.Should().Contain("/api/v2/authorization/request/{accessToken}").And.HaveCountGreaterThan(8);
        listed.Should().BeEquivalentTo([.. marked, .. CredentialPages.Addresses]);
    }

    [Fact]
    public void A_literal_route_in_the_place_of_a_credential_is_named_beside_it()
    {
        var routes = Routes(Extension(Actions(
            ("api/links/{token}/{group}", nameof(Sample.Marked)),
            ("api/links/groups/{id}", nameof(Sample.Plain)),
            ("API/Links/Groups", nameof(Sample.Plain)),
            ("api/links/{id}/deep", nameof(Sample.Plain)),
            ("api/other/elsewhere", nameof(Sample.Plain)),
            ("api/links", nameof(Sample.Plain)))));

        routes.Should().ContainSingle(route => route.Path == "/api/links/{token}")
            .Which.Except.Should().Equal("groups");
    }

    [Fact]
    public void A_parameter_that_is_no_credential_matches_any_value_and_the_longest_route_comes_first()
    {
        var routes = Routes(Extension(Actions(
            ("api/short/{token}/{group}", nameof(Sample.Marked)),
            ("api/{group}/links/{token}", nameof(Sample.Marked)),
            ("api/short/{token}/with/{proof}", nameof(Sample.Two)))));

        routes.Select(route => route.Path).Where(path => path.StartsWith("/api"))
            .Should().Equal("/api/short/{token}/with/{proof}", "/api/*/links/{token}", "/api/short/{token}");
    }

    [Fact]
    public void The_parameters_the_api_redacts_are_listed()
    {
        var extension = Extension(Actions());

        extension.GetProperty("queryParameters").EnumerateArray().Select(name => name.GetString())
            .Should().BeEquivalentTo("token", "secret", "access_token", "code", "user_code", "claim", "state", "platformUserId");
        extension.GetProperty("returnAddressParameters").EnumerateArray().Select(name => name.GetString())
            .Should().BeEquivalentTo("returnUrl", "redirect", "next");
    }

    [Fact]
    public void The_build_time_document_carries_the_extension()
    {
        var settings = new AspNetCoreOpenApiDocumentGeneratorSettings();
        NSwagDocumentConfiguration.Configure(settings, Actions());

        settings.DocumentProcessors.Should().Contain(processor => processor is CredentialRoutesDocumentProcessor);
    }

    [Theory]
    [InlineData("/(authenticated)/clock/config/[id]", "/clock/config/{id}")]
    [InlineData("/(unauthenticated)/guest/[[code]]", "/guest/{code}")]
    [InlineData("/(wrapped-public)/wrapped-link/[token=wrappedToken]", "/wrapped-link/{token}")]
    [InlineData("/(unauthenticated)/setup/(guided)/[item]", "/setup/{item}")]
    [InlineData("/", "/")]
    public void A_pages_address_is_its_route_id_without_groups_and_matchers(string routeId, string address) =>
        CredentialPages.Address(routeId).Should().Be(address);

    /// <summary>
    /// A listed page that moved would no longer be redacted. A page with a parameter named for a
    /// credential is listed; a clock face id has a common name, so that page is known by its place.
    /// </summary>
    [Fact]
    public void The_credential_pages_are_pages_of_the_app_and_none_named_for_a_credential_is_missing()
    {
        var pages = PageRouteIds.All.Select(CredentialPages.Address).ToList();

        pages.Should().Contain(CredentialPages.Addresses);
        pages.Where(page => CredentialPage().IsMatch(page)
                && !CredentialPages.Addresses.Any(address => page == address || page.StartsWith(address + "/")))
            .Should().BeEmpty();
        CredentialPages.Routes.Single(route => route.Prefix == "/clock/{id}").Except.Should().Equal("config");
    }

    [GeneratedRegex(@":[^}/]+(?=\})")]
    private static partial Regex Constraint();

    [GeneratedRegex(@"^/clock/|\{\w*(?:code|token|secret|key|claim)\w*\}", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialPage();
}
