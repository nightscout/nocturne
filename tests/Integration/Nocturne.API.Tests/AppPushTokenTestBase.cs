using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>A person with apps that register push tokens.</summary>
public abstract class AppPushTokenTestBase(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    protected const string Route = "/api/v4/app-push-tokens";
    protected const string AppId = "org.example.follow";

    private readonly List<HttpClient> _clients = [];

    protected Guid Person { get; private set; }

    protected string DirectToken { get; private set; } = null!;

    protected List<string> AllowedAppIds => Fixture.Services.GetRequiredService<IOptionsMonitor<AppPushOptions>>().CurrentValue.AllowedAppIds;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        AllowedAppIds.Add(AppId);
        await using var conn = await OpenPostgresAsync();
        (Person, DirectToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Widget Person");
    }

    public override async Task DisposeAsync()
    {
        AllowedAppIds.Clear();
        (await AuthenticatedClient.DeleteAsync("/api/v4/share")).EnsureSuccessStatusCode();
        _clients.ForEach(client => client.Dispose());
        await base.DisposeAsync();
    }

    protected static string NewToken() => Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray()).ToLowerInvariant();

    protected static JsonObject Body(string token, string install = "install-1", string environment = "production", string appId = AppId, string kind = "widget") =>
        new() { ["kind"] = kind, ["installId"] = install, ["token"] = token, ["environment"] = environment, ["appId"] = appId };

    protected HttpClient Keep(HttpClient client)
    {
        _clients.Add(client);
        return client;
    }

    /// <summary>An app that <paramref name="subject"/> connected on the consent page of <paramref name="host"/>.</summary>
    protected async Task<HttpClient> ConnectAppAsync(Guid subject, string scope = Scope.GlucoseRead, string? host = null) =>
        (await SignInAsync(subject, scope: scope, host: host)).App;

    /// <summary>
    /// A sign-in of the app <paramref name="clientId"/> on a phone of <paramref name="subject"/>, or of a new app.
    /// </summary>
    protected async Task<(HttpClient App, string ClientId, OAuthFlowResult Tokens)> SignInAsync(
        Guid subject, string? clientId = null, string scope = Scope.GlucoseRead, string? host = null)
    {
        using var session = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject));
        session.DefaultRequestHeaders.Host = host ?? Fixture.TenantHost;
        clientId ??= await AuthTestHelpers.RegisterOAuthClientAsync(session, scope: scope);
        var tokens = await AuthTestHelpers.ExecutePkceFlowAsync(session, clientId, scope: scope);
        var app = Keep(AuthTestHelpers.CreateBearerClient(Fixture, tokens.AccessToken));
        app.DefaultRequestHeaders.Host = host ?? Fixture.TenantHost;
        return (app, clientId, tokens);
    }

    protected async Task<Guid> NewPersonAsync(string name)
    {
        await using var conn = await OpenPostgresAsync();
        return (await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name)).SubjectId;
    }

    protected static async Task<Guid> RegisterAsync(HttpClient app, JsonObject body)
    {
        var response = await app.PostAsJsonAsync(Route, body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!["registration"]!["id"]!.GetValue<Guid>();
    }

    protected static async Task<JsonArray> ListAsync(HttpClient app) => JsonNode.Parse(await app.GetStringAsync(Route))!.AsArray();

    protected async Task<List<AppPushTokenEntity>> RowsAsync(Guid? tenant = null)
    {
        await using var db = Fixture.CreateDbContext(tenant ?? Fixture.TenantId);
        return await db.AppPushTokens.AsNoTracking().OrderBy(t => t.CreatedAt).ToListAsync();
    }
}
