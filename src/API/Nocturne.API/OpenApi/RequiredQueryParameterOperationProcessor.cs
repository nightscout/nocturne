using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using NSwag;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Marks a query parameter required when MVC answers 400 for its absence, as
/// <see cref="RequiredQueryParameterOperationTransformer"/> does for the runtime documents. NSwag reads
/// <c>ApiParameterDescription.IsRequired</c>, which holds only <c>[BindRequired]</c>, so a
/// <c>[Required]</c> string or a non-nullable string that the nullable annotations make
/// mandatory stays optional in the document.
/// </summary>
/// <remarks>
/// A missing value reaches validation as <c>null</c> only for a reference or nullable type. A
/// value type binds to its default and passes <c>[Required]</c>, so it is required only when
/// binding says so (<see cref="Configuration.QueryValueTypeBindingMetadataProvider"/>). A
/// collection parameter binds to an empty collection when no value is sent, so it passes too.
/// Only action parameters are read: a property of a query model that keeps a non-null initial
/// value passes the nullable annotations, and its metadata cannot show it.
/// </remarks>
public sealed class RequiredQueryParameterOperationProcessor : IOperationProcessor
{
    public bool Process(OperationProcessorContext context)
    {
        if (context is not AspNetCoreOperationProcessorContext { ApiDescription: { } description })
            return true;

        var required = RequiredNames(description);

        foreach (var parameter in context.OperationDescription.Operation.Parameters)
        {
            if (parameter.Kind == OpenApiParameterKind.Query && required.Contains(parameter.Name))
                parameter.IsRequired = true;
        }

        return true;
    }

    internal static HashSet<string> RequiredNames(ApiDescription description) =>
        description.ParameterDescriptions
            .Where(parameter => parameter.Source == BindingSource.Query && MvcRequires(parameter))
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);

    private static bool MvcRequires(ApiParameterDescription parameter) =>
        parameter.IsRequired
        || parameter.ModelMetadata is
        {
            MetadataKind: ModelMetadataKind.Parameter,
            IsRequired: true,
            IsReferenceOrNullableType: true,
            IsCollectionType: false,
        };
}
