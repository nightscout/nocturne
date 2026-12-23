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
public sealed class NightscoutUploadInputFormatter : SystemTextJsonInputFormatter
{
    private readonly JsonOptions _options;

    public NightscoutUploadInputFormatter(JsonOptions options, ILogger<SystemTextJsonInputFormatter> logger)
        : base(options, logger)
    {
        _options = options;
    }

    public override bool CanRead(InputFormatterContext context) =>
        NightscoutApiPath.Version(context.HttpContext.Request.Path) == 1
        && NightscoutUploadBody.OptionsFor(context.ModelType) == _options
        && base.CanRead(context);
}

/// <summary>Puts the formatters of the Nightscout-compatible paths ahead of MVC's own JSON input formatter.</summary>
public sealed class NightscoutJsonInputFormatterSetup(ILoggerFactory loggerFactory) : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions options)
    {
        var logger = loggerFactory.CreateLogger<SystemTextJsonInputFormatter>();
        options.InputFormatters.Insert(0, new NightscoutJsonInputFormatter(logger));
        options.InputFormatters.Insert(0, new NightscoutUploadInputFormatter(NightscoutUploadBody.Lenient, logger));
        options.InputFormatters.Insert(0, new NightscoutUploadInputFormatter(NightscoutUploadBody.ProfileTimes, logger));
    }
}
