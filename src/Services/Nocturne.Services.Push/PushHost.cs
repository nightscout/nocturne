using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;
using Nocturne.Infrastructure.Apns;
using Nocturne.Services.Push.Contracts;

namespace Nocturne.Services.Push;

/// <summary>
/// Sends pushes to an app with the key of its publisher, for the servers that the publisher allows. That key must
/// never be on a self-hosted server, so this runs only at the publisher, and no self-hosted bundle has it.
/// </summary>
/// <remarks>It stores nothing: what it knows is in its settings and in the request that it answers.</remarks>
internal static class PushHost
{
    /// <summary>Room for the largest body that Apple takes, and the fields around it.</summary>
    internal const int MaxRequestBodySize = 8 * 1024;

    /// <param name="replace">Runs after the services are registered, for a test that puts its own in their place.</param>
    internal static WebApplication Build(WebApplicationBuilder builder, Action<IServiceCollection>? replace = null)
    {
        builder.AddServiceDefaults();
        // Ahead of the configuration rules, so that a Logging:LogLevel setting still raises it.
        builder.Services.Configure<LoggerFilterOptions>(options =>
            options.Rules.Insert(0, new LoggerFilterRule(null, "Microsoft.AspNetCore", LogLevel.Warning, null)));
        builder.Services.PostConfigure<LoggerFilterOptions>(SilenceBadRequests);
        builder.Services.AddRequestPathRedactor<LongAddressesHidden>();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxRequestBodySize;
        });

        builder.Services.AddOptions<PushOptions>().BindConfiguration(PushOptions.Section)
            .Validate(options => options.Limits.AreUsable, "Each of Push:Limits must be more than zero");
        builder.Services.AddSingleton(services => services.GetRequiredService<IOptions<PushOptions>>().Value);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IApnsClient>(services =>
            new ApnsClient(services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<Callers>();
        builder.Services.AddSingleton<CallerLimits>();
        builder.Services.AddSingleton<AppleAccount>();
        builder.Services.AddSingleton<PushEndpoint>();

        replace?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapDefaultEndpoints();
        // Made here and not at the first request, so that the log says at the start what is missing.
        var push = app.Services.GetRequiredService<PushEndpoint>();
        app.MapPost(PushRoutes.Push, async context => await (await push.HandleAsync(context)).ExecuteAsync(context));
        return app;
    }

    /// <summary>
    /// Hides an address that is long enough to hold a push token or a caller key: a caller can put one in a wrong
    /// address. The whole address goes, since a key can have a slash in it. The redactor sees every text of the log,
    /// so what is short stays readable.
    /// </summary>
    private sealed class LongAddressesHidden : IRequestPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            redacted = path.Length > Callers.ShortestKey ? "/{hidden}" : null;
            return redacted is not null;
        }

        public bool TryRedactHost(string text, [NotNullWhen(true)] out string? redacted)
        {
            redacted = null;
            return false;
        }
    }

    /// <summary>
    /// Kestrel quotes a header that it cannot read, which can be the one with the caller key. These rules are the last
    /// ones, for each provider that has a rule, so that no setting turns the category on again.
    /// </summary>
    private static void SilenceBadRequests(LoggerFilterOptions options)
    {
        foreach (var provider in options.Rules.Select(rule => rule.ProviderName).Append(null).Distinct().ToList())
            options.Rules.Add(new LoggerFilterRule(provider, "Microsoft.AspNetCore.Server.Kestrel.BadRequests", LogLevel.None, null));
    }
}
