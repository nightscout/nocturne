using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Extensions.Options;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.API.Configuration;

/// <summary>
/// Gives the JSON output formatter the <see cref="FiniteDoubleConverter"/>, on its own copy of the options, which the
/// input formatter shares otherwise.
/// </summary>
public sealed class FiniteNumberOutputSetup(IOptions<JsonOptions> json) : IPostConfigureOptions<MvcOptions>
{
    public void PostConfigure(string? name, MvcOptions options)
    {
        var index = options.OutputFormatters.ToList().FindIndex(f => f is SystemTextJsonOutputFormatter);
        if (index < 0)
            return;

        var source = json.Value.JsonSerializerOptions;
        var copy = new JsonSerializerOptions(source)
        {
            // The framework gives its own formatter this encoder when none is set.
            Encoder = source.Encoder ?? JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        copy.Converters.Add(new FiniteDoubleConverter());
        options.OutputFormatters[index] = new SystemTextJsonOutputFormatter(copy);
    }
}
