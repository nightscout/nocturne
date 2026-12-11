using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Applies the rule of <see cref="RequiredQueryParameterOperationProcessor"/> to the runtime Scalar
/// documents. They leave a non-nullable string query parameter optional, and mark a
/// <c>[Required]</c> collection required, though MVC accepts one that is not sent.
/// </summary>
public sealed class RequiredQueryParameterOperationTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var requirements = RequiredQueryParameterOperationProcessor.QueryRequirements(context.Description);

        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            if (parameter.In == ParameterLocation.Query && parameter.Name is { } name
                && requirements.TryGetValue(name, out var required))
                parameter.Required = required;
        }

        return Task.CompletedTask;
    }
}
