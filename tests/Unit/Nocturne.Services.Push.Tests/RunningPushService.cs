using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Infrastructure.Apns;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Services.Push.Tests;

/// <summary>
/// The push service as it runs, on a real socket and with a fake Apple server behind it. The tests of the API that calls
/// it compile this file too, so they meet the real service and no copy of its format.
/// </summary>
internal sealed class RunningPushService : IAsyncDisposable
{
    internal const string Team = "TEAM000001";
    internal const string AppleKeyId = "KEY0000001";
    internal const string App = "org.example.app";

    private readonly List<WebApplication> _started = [];
    private readonly TimeProvider _clock;

    private RunningPushService(FakeAppleServer apple, TimeProvider clock)
    {
        (Apple, _clock) = (apple, clock);
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(apple.MakeKey(Team, AppleKeyId), out _);
        ApplePem = key.ExportPkcs8PrivateKeyPem();
    }

    public FakeAppleServer Apple { get; }
    public ListLoggerProvider Logs { get; } = new();
    public string CallerKey { get; } = NewKey();
    public string ApplePem { get; }

    public static async Task<RunningPushService> WithAppleAsync(TimeProvider clock) =>
        new(await FakeAppleServer.StartAsync(clock), clock);

    public static string NewKey() => RandomNumberGenerator.GetHexString(64);

    public Dictionary<string, string?> Settings(params (string Key, string? Value)[] changes)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Push:Apple:TeamId"] = Team,
            ["Push:Apple:KeyId"] = AppleKeyId,
            ["Push:Apple:PrivateKey"] = ApplePem,
            ["Push:Apple:AppIds:0"] = App,
            ["Push:Callers:hosted:Keys:0"] = CallerKey,
        };
        foreach (var (key, value) in changes)
            settings[key] = value;
        return settings;
    }

    /// <summary>Starts the service, and returns its address.</summary>
    public async Task<Uri> StartAsync(
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? replace = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(settings ?? Settings());
        var app = PushHost.Build(builder, services =>
        {
            services.AddSingleton(_clock);
            services.AddSingleton<IApnsClient>(new ApnsClient(_clock, () => Apple.Lead(ApnsClient.CreateHandler())));
            services.AddSingleton<ILoggerProvider>(Logs);
            replace?.Invoke(services);
        });
        _started.Add(app);
        await app.StartAsync();
        return new Uri(app.Urls.Single());
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var app in _started)
            await app.DisposeAsync();
        await Apple.DisposeAsync();
    }
}
