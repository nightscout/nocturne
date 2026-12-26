using Nocturne.Core.Constants;

namespace Nocturne.API.Services.Telemetry;

/// <summary>
/// How this server was installed. The published bundles and the chart name themselves in
/// <see cref="ServiceNames.ConfigKeys.InstallType"/>; an install that sets nothing, or a name not
/// listed here, is <see cref="Other"/>.
/// </summary>
/// <remarks>
/// Docker and Podman run one Compose bundle. Podman names itself in the <c>container</c> variable of
/// every container it starts, and Docker sets none, which tells the two apart.
/// </remarks>
public static class InstallType
{
    public const string Docker = "docker";
    public const string Podman = "podman";
    public const string Helm = "helm";
    public const string HomeAssistant = "home-assistant";
    public const string Proxmox = "proxmox";
    public const string Other = "other";

    public static string Of(IConfiguration configuration) =>
        configuration[ServiceNames.ConfigKeys.InstallType]?.Trim() switch
        {
            Docker => configuration["container"] == Podman ? Podman : Docker,
            Podman => Podman,
            Helm => Helm,
            HomeAssistant => HomeAssistant,
            Proxmox => Proxmox,
            _ => Other,
        };
}
