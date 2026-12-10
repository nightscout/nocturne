using Microsoft.AspNetCore.OpenApi;
using Nocturne.API.Configuration;

namespace Nocturne.API.OpenApi;

/// <summary>
/// The transformers of the runtime documents Scalar renders. "nocturne" and "nightscout" differ only
/// in the operations they include, so each takes all of these and sets only its own
/// <see cref="OpenApiOptions.ShouldInclude"/>.
/// </summary>
public static class RuntimeOpenApiTransformers
{
    public static OpenApiOptions AddSharedTransformers(this OpenApiOptions options)
    {
        options.AddOperationTransformer<SummaryToDescriptionOperationTransformer>();
        options.AddOperationTransformer<RequiredQueryParameterOperationTransformer>();
        options.AddOperationTransformer<ControllerTagOperationTransformer>();
        options.AddOperationTransformer<SecurityRequirementOperationTransformer>();
        options.AddSchemaTransformer<NumericSchemaTransformer>();
        options.AddDocumentTransformer<TagDescriptionDocumentTransformer>();
        options.AddDocumentTransformer<SecuritySchemeDocumentTransformer>();
        options.AddDocumentTransformer<IntroductionDocumentTransformer>();
        options.AddDocumentTransformer<ScalarExtensionsDocumentTransformer>();
        return options;
    }
}
