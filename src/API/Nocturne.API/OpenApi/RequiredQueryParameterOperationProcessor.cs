using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using NSwag;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Marks each query parameter required exactly when MVC answers 400 for its absence, and optional
/// otherwise, as <see cref="RequiredQueryParameterOperationTransformer"/> does for the runtime
/// documents. NSwag reads <c>ApiParameterDescription.IsRequired</c>, which holds only
/// <c>[BindRequired]</c>, so a <c>[Required]</c> string or a non-nullable string that the nullable
/// annotations make mandatory would stay optional in the document.
/// </summary>
/// <remarks>
/// A parameter that is not sent is validated as <c>null</c>, so <c>[Required]</c> refuses it
/// whatever its type, default or not. A value type without <c>[Required]</c> is required only when
/// binding says so (<see cref="Configuration.QueryValueTypeBindingMetadataProvider"/>), since its
/// metadata reads required either way. A collection parameter binds to an empty collection when no
/// value is sent, so it passes.
/// A property of a query model is decided only by <c>[BindRequired]</c>, and otherwise keeps what
/// the generator gave it: whether MVC refuses it depends on its initial value, which its metadata
/// cannot show.
/// </remarks>
public sealed class RequiredQueryParameterOperationProcessor : IOperationProcessor
{
    public bool Process(OperationProcessorContext context)
    {
        if (context is not AspNetCoreOperationProcessorContext { ApiDescription: { } description })
            return true;

        var requirements = QueryRequirements(description);

        foreach (var parameter in context.OperationDescription.Operation.Parameters)
        {
            if (parameter.Kind == OpenApiParameterKind.Query && requirements.TryGetValue(parameter.Name, out var required))
                parameter.IsRequired = required;
        }

        return true;
    }

    /// <summary>
    /// Whether MVC refuses a request without each query parameter of <paramref name="description"/>, by
    /// name. A name holding only properties of a query model without <c>[BindRequired]</c> is left out.
    /// </summary>
    internal static IReadOnlyDictionary<string, bool> QueryRequirements(ApiDescription description) =>
        description.ParameterDescriptions
            .Where(parameter => parameter.Source == BindingSource.Query
                && (parameter.IsRequired || parameter.ModelMetadata?.MetadataKind == ModelMetadataKind.Parameter))
            .GroupBy(parameter => parameter.Name, StringComparer.Ordinal)
            .ToDictionary(named => named.Key, named => named.Any(MvcRequires), StringComparer.Ordinal);

    private static bool MvcRequires(ApiParameterDescription parameter) =>
        parameter.IsRequired
        || parameter.ModelMetadata is { IsRequired: true, IsCollectionType: false } metadata
            && (metadata.IsReferenceOrNullableType || metadata.ValidatorMetadata.OfType<RequiredAttribute>().Any());
}
