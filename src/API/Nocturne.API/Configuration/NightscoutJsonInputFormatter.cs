using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Extensions.Options;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.API.Configuration;

/// <summary>
/// Reads request bodies on Nightscout-compatible paths (v1-v3) with MVC's default JSON options,
/// except that an uploader's lowercase <c>id</c> stays a plain field instead of binding to
/// <c>_id</c> (<see cref="IgnoredBasePropertyModifier"/>). <see cref="NightscoutJsonBody"/> reads a
/// <see cref="System.Text.Json.JsonElement"/> body with the same options.
/// </summary>
public sealed class NightscoutJsonInputFormatter : SystemTextJsonInputFormatter
{
    public NightscoutJsonInputFormatter(ILogger<SystemTextJsonInputFormatter> logger)
        : base(NightscoutJsonBody.Shared, logger)
    {
    }

    public override bool CanRead(InputFormatterContext context) =>
        NightscoutApiPath.Version(context.HttpContext.Request.Path) is not null && base.CanRead(context);
}

/// <summary>
/// Binds a v1 action's typed document as <see cref="NightscoutUploadBody"/> reads a <see cref="System.Text.Json.JsonElement"/>
/// body, so every v1 write of a collection accepts the same document.
/// </summary>
public sealed class NightscoutUploadInputFormatter(NightscoutJsonInputFormatter json) : IInputFormatter
{
    public bool CanRead(InputFormatterContext context) =>
        NightscoutApiPath.Version(context.HttpContext.Request.Path) == 1
        && NightscoutUploadBody.OptionsFor(context.ModelType) is not null
        && json.CanRead(context);

    public async Task<InputFormatterResult> ReadAsync(InputFormatterContext context)
    {
        var document = await json.ReadAsync(new InputFormatterContext(
            context.HttpContext, context.ModelName, context.ModelState,
            context.Metadata.GetMetadataForType(typeof(JsonElement)), context.ReaderFactory, context.TreatEmptyInputAsDefaultValue));
        if (document is not { HasError: false, Model: JsonElement body })
            return document;

        try
        {
            return NightscoutUploadBody.ReadObject(body, context.ModelType) is { } read
                ? await InputFormatterResult.SuccessAsync(read)
                : await InputFormatterResult.NoValueAsync();
        }
        catch (JsonException ex)
        {
            context.ModelState.TryAddModelError(ex.Path ?? context.ModelName, "The document holds a value that cannot be read.");
            return await InputFormatterResult.FailureAsync();
        }
    }
}

/// <summary>Puts the formatters of the Nightscout-compatible paths ahead of MVC's own JSON input formatter.</summary>
public sealed class NightscoutJsonInputFormatterSetup(ILoggerFactory loggerFactory) : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions options)
    {
        var json = new NightscoutJsonInputFormatter(loggerFactory.CreateLogger<SystemTextJsonInputFormatter>());
        options.InputFormatters.Insert(0, json);
        options.InputFormatters.Insert(0, new NightscoutUploadInputFormatter(json));
    }
}
