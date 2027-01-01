using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;

namespace Nocturne.Aspire.Host;

/// <summary>The parameters that have a value of their own until somebody configures another.</summary>
internal static class StackParameters
{
    /// <summary>
    /// A parameter that a local start reads from the configuration, with <paramref name="otherwise"/> as its value when
    /// none is set. A publish always takes <paramref name="otherwise"/>, so that no value on the publishing machine
    /// decides which variables the published files show as blank.
    /// </summary>
    public static IResourceBuilder<ParameterResource> AddStackParameter(
        this IDistributedApplicationBuilder builder, string name, string otherwise = "", bool secret = false) =>
#pragma warning disable RS0030 // The value it is given is the configured one.
        builder.AddParameter(
            name,
            builder.ExecutionContext.IsRunMode ? builder.Configuration.ParameterOr(name, otherwise) : otherwise,
            secret: secret);
#pragma warning restore RS0030

    /// <summary>
    /// The configured value of parameter <paramref name="name"/> in each form that Aspire accepts: with hyphens, then with
    /// the underscores a shell needs, an empty one counting as none. Aspire looks for neither when it is given a value.
    /// </summary>
    public static string ParameterOr(this IConfiguration configuration, string name, string otherwise) =>
        configuration[$"Parameters:{name}"] is { Length: > 0 } value ? value
        : configuration[$"Parameters:{name.Replace('-', '_')}"] is { Length: > 0 } exported ? exported
        : otherwise;
}
