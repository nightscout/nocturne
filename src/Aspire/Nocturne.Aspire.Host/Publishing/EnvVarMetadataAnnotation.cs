using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Nocturne.Aspire.Host.Publishing;

/// <summary>
/// Carries deployment UI metadata for the environment variables a resource
/// contributes to published output (.env.example, Portainer template, etc.).
/// </summary>
public sealed class EnvVarMetadataAnnotation : IResourceAnnotation
{
    /// <summary>Human-readable label shown in deployment UIs.</summary>
    public required string Label { get; init; }

    /// <summary>Optional hint shown beneath the field in deployment UIs.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// Pre-filled default value. For project/container resources, applies to
    /// the generated <c>_IMAGE</c> variable.
    /// </summary>
    public string? Default { get; init; }

    /// <summary>
    /// For project/container resources: label for the generated <c>_PORT</c>
    /// variable. Omit to exclude the port var from deployment templates.
    /// </summary>
    public string? PortLabel { get; init; }

    /// <summary>
    /// True for a parameter the operator must set before the first run. Decides the required group
    /// of <c>.env.example</c>.
    /// </summary>
    public bool Required { get; init; }

    /// <summary>
    /// True for a secret parameter a deployment form shows: the installer fills it with a random
    /// value and the example leaves it blank.
    /// </summary>
    internal static bool IsGeneratedSecret(ParameterResource parameter)
        => parameter.Secret && HasPublishMetadata(parameter);

    /// <summary>True for a resource a deployment form shows, which is what carries this annotation.</summary>
    internal static bool HasPublishMetadata(IResource resource)
        => resource.Annotations.OfType<EnvVarMetadataAnnotation>().Any();
}

/// <summary>The group of <c>.env.example</c> a variable belongs to.</summary>
public enum EnvVarGroup
{
    /// <summary>The operator must set it before the first run.</summary>
    Required,

    /// <summary>It has a default that works.</summary>
    Configuration,

    /// <summary>The AppHost declares it optional: no publish metadata and a blank value.</summary>
    Optional,
}

/// <summary>Serializable entry written to <c>env-metadata.json</c> during publish.</summary>
public sealed record EnvVarMetadataEntry(
    string Name,
    string Label,
    string? Description,
    string? Default,
    EnvVarGroup Group)
{
    /// <summary>
    /// True for a generated secret (<see cref="EnvVarMetadataAnnotation.IsGeneratedSecret"/>), whose value
    /// the published files never carry, whatever its default.
    /// </summary>
    public bool? Secret { get; init; }
}

public static class EnvVarMetadataExtensions
{
    /// <summary>
    /// Attaches deployment UI metadata to a parameter resource. The env var
    /// name is derived from the parameter's Aspire name (uppercased,
    /// hyphens → underscores). <paramref name="required"/> marks a value the
    /// operator must set before the first run.
    /// </summary>
    public static IResourceBuilder<ParameterResource> WithPublishMetadata(
        this IResourceBuilder<ParameterResource> builder,
        string label,
        string? description = null,
        string? defaultValue = null,
        bool required = false)
        => builder.WithAnnotation(
            new EnvVarMetadataAnnotation
            {
                Label = label,
                Description = description,
                Default = defaultValue,
                Required = required,
            },
            ResourceAnnotationMutationBehavior.Replace);

    /// <summary>
    /// Attaches deployment UI metadata for the <c>_IMAGE</c> (and optionally
    /// <c>_PORT</c>) env vars generated for a containerised project or service.
    /// </summary>
    public static IResourceBuilder<T> WithPublishImageMetadata<T>(
        this IResourceBuilder<T> builder,
        string imageLabel,
        string? imageDefault = null,
        string? portLabel = null)
        where T : IResource
        => builder.WithAnnotation(
            new EnvVarMetadataAnnotation
            {
                Label = imageLabel,
                Default = imageDefault,
                PortLabel = portLabel,
            },
            ResourceAnnotationMutationBehavior.Replace);
}
