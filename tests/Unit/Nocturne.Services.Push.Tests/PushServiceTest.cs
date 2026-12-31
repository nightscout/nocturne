using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Infrastructure.Apns;
using Nocturne.Services.Push.Contracts;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Services.Push.Tests;

/// <summary>The service on a real socket, which sends to a fake Apple server. The test server of ASP.NET has no body limit.</summary>
public abstract class PushServiceTest : IAsyncLifetime
{
    protected const string Team = "TEAM000001";
    protected const string AppleKeyId = "KEY0000001";
    protected const string App = "org.example.app";

    protected static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly List<WebApplication> _started = [];
    private readonly List<HttpClient> _clients = [];

    protected TimerObservingClock Clock { get; } = new(Start);
    protected FakeAppleServer Apple { get; private set; } = null!;
    protected ListLoggerProvider Logs { get; } = new();
    protected string CallerKey { get; } = NewKey();
    protected string ApplePem { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Apple = await FakeAppleServer.StartAsync(Clock);
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Apple.MakeKey(Team, AppleKeyId), out _);
        ApplePem = key.ExportPkcs8PrivateKeyPem();
    }

    public async Task DisposeAsync()
    {
        _clients.ForEach(client => client.Dispose());
        foreach (var app in _started)
            await app.DisposeAsync();
        await Apple.DisposeAsync();
    }

    protected static string NewKey() => RandomNumberGenerator.GetHexString(64);

    protected Dictionary<string, string?> Settings(params (string Key, string? Value)[] changes)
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

    /// <summary>Starts the service, and returns a client with the key of the caller.</summary>
    protected async Task<HttpClient> StartAsync(
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? replace = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(settings ?? Settings());
        var app = PushHost.Build(builder, services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IApnsClient>(new ApnsClient(Clock, () => Apple.Lead(ApnsClient.CreateHandler())));
            services.AddSingleton<ILoggerProvider>(Logs);
            replace?.Invoke(services);
        });
        _started.Add(app);
        await app.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = Eventually.DefaultPatience };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CallerKey);
        _clients.Add(client);
        return client;
    }

    protected static PushRequest Widget() => new()
    {
        Kind = PushKinds.Widget,
        AppId = App,
        Environment = PushEnvironments.Production,
        Token = RandomNumberGenerator.GetHexString(64, lowercase: true),
        LifetimeSeconds = 600,
        CollapseId = "widgets",
    };

    /// <summary>The body of a good request, for a test that changes a part of it.</summary>
    protected static JsonObject WidgetJson() => (JsonObject)JsonSerializer.SerializeToNode(Widget())!;

    protected static Task<HttpResponseMessage> PostAsync(HttpClient service, string body) =>
        service.PostAsync(PushRoutes.Push, new StringContent(body, Encoding.UTF8, "application/json"));

    protected static async Task<PushAnswer> AnswerAsync(HttpClient service, PushRequest? request = null)
    {
        using var response = await service.PostAsJsonAsync(PushRoutes.Push, request ?? Widget());
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<PushAnswer>())!;
    }

    protected static async Task<string> RefusalAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.Should().Be(status);
        var refusal = await response.Content.ReadFromJsonAsync<PushRefusal>();
        refusal!.Detail.Should().NotBeNullOrEmpty();
        return refusal.Code;
    }
}
