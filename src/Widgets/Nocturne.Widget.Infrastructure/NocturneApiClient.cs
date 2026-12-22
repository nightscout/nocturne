using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Widget.Contracts;
using Nocturne.Widget.Contracts.Live;

namespace Nocturne.Widget.Infrastructure;

/// <summary>
/// Reads the Nocturne API with the widget's OAuth access token, which it refreshes when needed.
/// </summary>
public class NocturneApiClient : INocturneApiClient, ILiveSummarySource
{
    private readonly ICredentialStore _credentialStore;
    private readonly IOAuthService _oauthService;
    private readonly HttpClient _httpClient;
    private readonly ILogger<NocturneApiClient> _logger;

    /// <summary>
    /// Initializes a new instance of the NocturneApiClient
    /// </summary>
    /// <param name="credentialStore">The credential store for authentication</param>
    /// <param name="oauthService">The OAuth service for token management</param>
    /// <param name="httpClient">The HTTP client for API requests</param>
    /// <param name="logger">The logger instance</param>
    public NocturneApiClient(
        ICredentialStore credentialStore,
        IOAuthService oauthService,
        HttpClient httpClient,
        ILogger<NocturneApiClient> logger
    )
    {
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _oauthService = oauthService ?? throw new ArgumentNullException(nameof(oauthService));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<LiveSession?> GetSessionAsync(CancellationToken cancellationToken)
    {
        var valid = await _oauthService.EnsureValidTokenAsync();
        var credentials = await _credentialStore.GetCredentialsAsync();
        if (credentials is null)
        {
            return null;
        }

        return valid
            ? new LiveSession(credentials.ApiUrl, credentials.AccessToken)
            : throw new InvalidOperationException("The access token could not be refreshed");
    }

    /// <summary>
    /// Reads three hours and the predictions, which is what the desktop companion writes to the glucose
    /// file, so the file is the same whichever of them wrote it.
    /// </summary>
    public async Task<string> ReadSummaryAsync(CancellationToken cancellationToken)
    {
        using var response = await SendWithRefreshAsync(
            "/api/v4/summary?hours=3&includePredictions=true", cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<MultiPeriodStatistics?> GetStatisticsAsync() =>
        GetJsonAsync<MultiPeriodStatistics>("/api/v4/statistics/periods");

    /// <inheritdoc />
    public Task<DeviceAgesResponse?> GetDeviceAgesAsync() =>
        GetJsonAsync<DeviceAgesResponse>("/api/v4/deviceage/all");

    /// <inheritdoc />
    public Task<PaginatedResponse<ApsSnapshot>?> GetLoopStatusAsync() =>
        GetJsonAsync<PaginatedResponse<ApsSnapshot>>("/api/v4/device-status/aps?limit=1&sort=timestamp_desc");

    /// <summary>
    /// Issues an authenticated GET to <paramref name="path"/> and deserializes the JSON body,
    /// transparently refreshing the access token once on a 401. Returns default on any failure.
    /// </summary>
    private async Task<T?> GetJsonAsync<T>(string path)
    {
        try
        {
            var response = await SendWithRefreshAsync(path);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching {Path} from Nocturne API", path);
            return default;
        }
    }

    /// <summary>
    /// Issues an authorized GET, transparently refreshing the access token once and retrying on a
    /// 401. The (possibly still-401) response is returned for the caller to status-check.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRefreshAsync(
        string path, CancellationToken cancellationToken = default)
    {
        var response = await SendAuthorizedGetAsync(path, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.LogDebug("Received 401, attempting token refresh");
            var refreshResult = await _oauthService.RefreshTokenAsync();
            if (!refreshResult.Success)
            {
                _logger.LogWarning("API request failed after token refresh attempt");
                return response;
            }

            response = await SendAuthorizedGetAsync(path, cancellationToken);
        }

        return response;
    }

    private async Task<HttpResponseMessage> SendAuthorizedGetAsync(
        string path, CancellationToken cancellationToken)
    {
        if (!await _oauthService.EnsureValidTokenAsync())
        {
            _logger.LogWarning("No valid credentials available for API request");
            throw new InvalidOperationException("No valid credentials available");
        }

        var credentials = await _credentialStore.GetCredentialsAsync()
            ?? throw new InvalidOperationException("No credentials available after token validation");

        var baseUrl = credentials.ApiUrl.TrimEnd('/');
        var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);

        return await _httpClient.SendAsync(request, cancellationToken);
    }
}
