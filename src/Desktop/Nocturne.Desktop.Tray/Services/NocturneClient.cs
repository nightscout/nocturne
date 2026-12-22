using Nocturne.Widget.Contracts.Live;

namespace Nocturne.Desktop.Tray.Services;

/// <summary>Reads the summary for the server in the settings, as the person signed in to the tray.</summary>
public sealed class NocturneClient(SettingsService settingsService, OidcAuthService authService) : ILiveSummarySource
{
    public async Task<LiveSession?> GetSessionAsync(CancellationToken cancellationToken) =>
        await authService.GetCredentialsAsync(cancellationToken) is { } credentials
            ? new LiveSession(credentials.ApiUrl, credentials.AccessToken)
            : null;

    public async Task<string> ReadSummaryAsync(CancellationToken cancellationToken)
    {
        using var response = await authService.GetAsync(
            $"/api/v4/summary?hours={settingsService.Settings.ChartHours}&includePredictions=false",
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }
}
