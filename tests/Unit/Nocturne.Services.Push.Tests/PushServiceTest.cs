using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Services.Push.Contracts;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Services.Push.Tests;

/// <summary>The service on a real socket, which sends to a fake Apple server. The test server of ASP.NET has no body limit.</summary>
public abstract class PushServiceTest : IAsyncLifetime
{
    protected const string Team = RunningPushService.Team;
    protected const string AppleKeyId = RunningPushService.AppleKeyId;
    protected const string App = RunningPushService.App;

    protected static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly List<HttpClient> _clients = [];
    private RunningPushService _service = null!;

    protected TimerObservingClock Clock { get; } = new(Start);
    protected FakeAppleServer Apple => _service.Apple;
    protected ListLoggerProvider Logs => _service.Logs;
    protected string CallerKey => _service.CallerKey;
    protected string ApplePem => _service.ApplePem;

    public async Task InitializeAsync() => _service = await RunningPushService.WithAppleAsync(Clock);

    public async Task DisposeAsync()
    {
        _clients.ForEach(client => client.Dispose());
        await _service.DisposeAsync();
    }

    protected static string NewKey() => RunningPushService.NewKey();

    protected Dictionary<string, string?> Settings(params (string Key, string? Value)[] changes) => _service.Settings(changes);

    /// <summary>Starts the service, and returns a client with the key of the caller.</summary>
    protected async Task<HttpClient> StartAsync(
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? replace = null)
    {
        var client = new HttpClient
        {
            BaseAddress = await _service.StartAsync(settings, replace),
            Timeout = Eventually.DefaultPatience,
        };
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
