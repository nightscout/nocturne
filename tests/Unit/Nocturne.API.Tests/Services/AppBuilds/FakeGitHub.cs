using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.AppBuilds;

namespace Nocturne.API.Tests.Services.AppBuilds;

/// <summary>
/// A stub of the GitHub REST API behind <see cref="GitHubBuildAppClient"/>. A route answers with the
/// first matching handler; an unrouted call answers 599 so a test sees it fail.
/// </summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    public const long InstallationId = 4242;
    public const string Repository = "alice/my-aaps";
    public const string LinkerLogin = "alice";
    public const long LinkerId = 1001;

    private readonly List<(HttpMethod Method, string PathAndQuery, Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond)> _routes = [];

    public List<Recorded> Requests { get; } = [];

    /// <summary>
    /// Starts an hour after the runs the helpers here describe. <see cref="AppBuildInstallState"/> cannot
    /// take it: its protector checks its expiry against the system clock.
    /// </summary>
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 1, 9, 21, 0, TimeSpan.Zero));

    public RSA Key { get; } = RSA.Create(2048);

    public GitHubBuildAppOptions Options { get; }

    public FakeGitHub()
    {
        Options = new GitHubBuildAppOptions
        {
            Slug = "nocturne-builds",
            ClientId = "Iv23client",
            ClientSecret = "client-secret",
            PrivateKey = Key.ExportRSAPrivateKeyPem(),
        };
        On(HttpMethod.Post, $"/app/installations/{InstallationId}/access_tokens",
            _ => Json(HttpStatusCode.Created, new { token = "ghs_installation", expires_at = Time.GetUtcNow().AddHours(1) }));
    }

    public GitHubBuildAppClient CreateClient(Microsoft.Extensions.Logging.ILogger<GitHubBuildAppClient>? logger = null, GitHubBuildAppOptions? options = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(this, disposeHandler: false));
        return new GitHubBuildAppClient(factory.Object, Microsoft.Extensions.Options.Options.Create(options ?? Options), Time,
            logger ?? NullLogger<GitHubBuildAppClient>.Instance);
    }

    /// <summary>Replaces any route for the same method and path.</summary>
    public FakeGitHub On(HttpMethod method, string pathAndQuery, Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        OnAsync(method, pathAndQuery, request => Task.FromResult(respond(request)));

    /// <summary>As <see cref="On"/>, for an answer that waits on something the test controls.</summary>
    public FakeGitHub OnAsync(HttpMethod method, string pathAndQuery, Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
    {
        _routes.RemoveAll(route => route.Method == method && route.PathAndQuery == pathAndQuery);
        _routes.Add((method, pathAndQuery, respond));
        return this;
    }

    public FakeGitHub OnRepository(bool isPrivate = true, bool isTemplate = false, string? template = "nightscout/aaps-builder") =>
        On(HttpMethod.Get, $"/repos/{Repository}", _ => Json(HttpStatusCode.OK, new
        {
            full_name = Repository,
            @private = isPrivate,
            is_template = isTemplate,
            default_branch = "main",
            html_url = $"https://github.com/{Repository}",
            template_repository = template is null ? null : new { full_name = template },
        })).OnLinkerPermission("admin");

    /// <summary>The linker's role on <see cref="Repository"/>, as the collaborator permission endpoint reports it.</summary>
    public FakeGitHub OnLinkerPermission(string permission, long userId = LinkerId) =>
        On(HttpMethod.Get, $"/repos/{Repository}/collaborators/{LinkerLogin}/permission", _ => Json(HttpStatusCode.OK, new
        {
            permission,
            role_name = permission,
            user = new { login = LinkerLogin, id = userId, permissions = new { admin = permission == "admin" } },
        }));

    public FakeGitHub OnUserFlow(params long[] reachableInstallations) =>
        On(HttpMethod.Post, "https://github.com/login/oauth/access_token", _ => Json(HttpStatusCode.OK, new { access_token = "ghu_user", token_type = "bearer" }))
            .On(HttpMethod.Get, "/user/installations?per_page=100&page=1", _ => Json(HttpStatusCode.OK, new
            {
                total_count = reachableInstallations.Length,
                installations = reachableInstallations.Select(id => new { id, account = new { login = "alice", type = "User" } }),
            }))
            .On(HttpMethod.Delete, "/applications/Iv23client/token", _ => new HttpResponseMessage(HttpStatusCode.NoContent))
            .On(HttpMethod.Get, "/user", _ => Json(HttpStatusCode.OK, new { login = LinkerLogin, id = LinkerId }))
            .OnUserRepositories((Repository, true));

    /// <summary>The installation's repositories as the authorizing user sees them, with whether they administer each.</summary>
    public FakeGitHub OnUserRepositories(params (string FullName, bool Admin)[] repositories) =>
        On(HttpMethod.Get, $"/user/installations/{InstallationId}/repositories?per_page=100&page=1", _ => Json(HttpStatusCode.OK, new
        {
            total_count = repositories.Length,
            repositories = repositories.Select(r => new
            {
                full_name = r.FullName,
                @private = true,
                is_template = false,
                html_url = $"https://github.com/{r.FullName}",
                permissions = new { admin = r.Admin, push = true, pull = true },
            }),
        }));

    public FakeGitHub OnInstallationRepositories(params string[] fullNames) =>
        On(HttpMethod.Get, "/installation/repositories?per_page=100&page=1", _ => Json(HttpStatusCode.OK, new
        {
            total_count = fullNames.Length,
            repositories = fullNames.Select(name => new { full_name = name, @private = true, is_template = false, html_url = $"https://github.com/{name}" }),
        }));

    public FakeGitHub OnSecrets(params string[] names) =>
        On(HttpMethod.Get, $"/repos/{Repository}/actions/secrets?per_page=100", _ => Json(HttpStatusCode.OK, new
        {
            total_count = names.Length,
            secrets = names.Select(name => new { name, created_at = "2026-11-01T00:00:00Z", updated_at = "2026-11-01T00:00:00Z" }),
        }));

    /// <summary>Run <paramref name="runId"/> of <see cref="Repository"/>, as a run of the workflow file at <paramref name="path"/>.</summary>
    public FakeGitHub OnRun(long runId, string path = ".github/workflows/build.yml", string status = "completed", string? conclusion = "success") =>
        On(HttpMethod.Get, $"/repos/{Repository}/actions/runs/{runId}", _ => Json(HttpStatusCode.OK, new
        {
            id = runId,
            run_number = 12,
            display_title = "Build AAPS 4.0.1 (fullRelease)",
            status,
            conclusion,
            path,
            created_at = "2026-12-01T08:00:00Z",
            updated_at = "2026-12-01T08:21:00Z",
            html_url = $"https://github.com/{Repository}/actions/runs/{runId}",
        }));

    /// <summary>The first page of the run's jobs.</summary>
    public FakeGitHub OnRunJobs(long runId, params object[] jobs) => OnRunJobsPage(runId, 1, jobs);

    public FakeGitHub OnRunJobsPage(long runId, int page, params object[] jobs) =>
        On(HttpMethod.Get, RunJobsPath(runId, page), _ => Json(HttpStatusCode.OK, new { total_count = jobs.Length, jobs }));

    /// <summary>The first page of the run's artifacts.</summary>
    public FakeGitHub OnRunArtifacts(long runId, params object[] artifacts) => OnRunArtifactsPage(runId, 1, artifacts);

    public FakeGitHub OnRunArtifactsPage(long runId, int page, params object[] artifacts) =>
        On(HttpMethod.Get, RunArtifactsPath(runId, page), _ => Json(HttpStatusCode.OK, new { total_count = artifacts.Length, artifacts }));

    public static string RunJobsPath(long runId, int page = 1) =>
        $"/repos/{Repository}/actions/runs/{runId}/jobs?per_page=100&page={page}";

    public static string RunArtifactsPath(long runId, int page = 1) =>
        $"/repos/{Repository}/actions/runs/{runId}/artifacts?per_page=100&page={page}";

    /// <summary>GitHub's 404, which it sends for a thing it does not have and for one the token cannot see.</summary>
    public static HttpResponseMessage NotFound() => Json(HttpStatusCode.NotFound, new
    {
        message = "Not Found",
        documentation_url = "https://docs.github.com/rest",
        status = "404",
    });

    public static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new Recorded(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));

        var key = request.RequestUri!.Host == "api.github.com" ? request.RequestUri.PathAndQuery : request.RequestUri.ToString();
        var route = _routes.FirstOrDefault(r => r.Method == request.Method && r.PathAndQuery == key);
        return route.Respond is null ? new HttpResponseMessage((HttpStatusCode)599) : await route.Respond(request);
    }

    public sealed record Recorded(HttpMethod Method, Uri Uri, string? Authorization, string? Body)
    {
        public string Path => Uri.Host == "api.github.com" ? Uri.PathAndQuery : Uri.ToString();
    }
}
