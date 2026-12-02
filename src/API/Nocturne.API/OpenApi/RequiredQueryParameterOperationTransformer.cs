using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Microsoft OpenAPI transformer that applies the rule of
/// <see cref="RequiredQueryParameterOperationProcessor"/> to the runtime Scalar documents, which
/// leave a non-nullable string query parameter optional.
/// </summary>
public sealed class RequiredQueryParameterOperationTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var required = RequiredQueryParameterOperationProcessor.RequiredNames(context.Description);

        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            if (parameter.In == ParameterLocation.Query && parameter.Name is { } name && required.Contains(name))
                parameter.Required = true;
        }

        return Task.CompletedTask;
    }
}
