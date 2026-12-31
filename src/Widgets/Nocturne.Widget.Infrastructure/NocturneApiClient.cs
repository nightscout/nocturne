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
    private readonly IOAuthService _oauthService;
    private readonly ILogger<NocturneApiClient> _logger;

    /// <summary>
    /// Initializes a new instance of the NocturneApiClient
    /// </summary>
    /// <param name="oauthService">The OAuth service that sends the authorized requests</param>
    /// <param name="logger">The logger instance</param>
    public NocturneApiClient(
        IOAuthService oauthService,
        ILogger<NocturneApiClient> logger
    )
    {
        _oauthService = oauthService ?? throw new ArgumentNullException(nameof(oauthService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<LiveSession?> GetSessionAsync(CancellationToken cancellationToken)
    {
        var credentials = await _oauthService.GetValidCredentialsAsync(cancellationToken);
        return credentials is null ? null : new LiveSession(credentials.ApiUrl, credentials.AccessToken);
    }

    /// <summary>
    /// Reads three hours and the predictions, which is what the desktop companion writes to the glucose
    /// file, so the file is the same whichever of them wrote it.
    /// </summary>
    public async Task<string> ReadSummaryAsync(CancellationToken cancellationToken)
    {
        using var response = await _oauthService.GetAsync(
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
        GetJsonAsync<PaginatedResponse<ApsSnapshot>>(
            "/api/v4/device-status/aps?limit=1&sort=timestamp_desc", LiveSummary.ReadLimit);

    /// <summary>
    /// Issues an authorized GET to <paramref name="path"/> and deserializes the JSON body. Returns default on any
    /// failure but a refusal (<see cref="AccessRefusal"/>), which it throws, and when there is no answer within <paramref name="limit"/>.
    /// </summary>
    private async Task<T?> GetJsonAsync<T>(string path, TimeSpan? limit = null)
    {
        try
        {
            using var cut = new CancellationTokenSource(limit ?? Timeout.InfiniteTimeSpan);
            using var response = await _oauthService.GetAsync(path, cut.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(ServerJson.Options, cut.Token);
        }
        catch (Exception ex) when (!AccessRefusal.Is(ex))
        {
            _logger.LogError(ex, "Error fetching {Path} from Nocturne API", path);
            return default;
        }
    }
}
