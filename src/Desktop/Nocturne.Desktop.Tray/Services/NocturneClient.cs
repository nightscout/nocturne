using System.Net.Http.Headers;
using Nocturne.Widget.Contracts.Live;

namespace Nocturne.Desktop.Tray.Services;

/// <summary>Reads the summary for the server in the settings, as the person signed in to the tray.</summary>
public sealed class NocturneClient(SettingsService settingsService, OidcAuthService authService)
    : ILiveSummarySource, IDisposable
{
    private readonly HttpClient _http = new();

    public async Task<LiveSession?> GetSessionAsync(CancellationToken cancellationToken)
    {
        var serverUrl = settingsService.Settings.ServerUrl;
        if (string.IsNullOrWhiteSpace(serverUrl) || !authService.IsAuthenticated)
            return null;

        if (await authService.GetAccessTokenAsync() is { Length: > 0 } token)
            return new LiveSession(serverUrl, token);

        return authService.IsAuthenticated
            ? throw new InvalidOperationException("The access token could not be refreshed")
            : null;
    }

    public async Task<string> ReadSummaryAsync(CancellationToken cancellationToken)
    {
        var session = await GetSessionAsync(cancellationToken)
            ?? throw new InvalidOperationException("No one is signed in");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{session.ServerUrl}/api/v4/summary?hours={settingsService.Settings.ChartHours}&includePredictions=false");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public void Dispose() => _http.Dispose();
}
