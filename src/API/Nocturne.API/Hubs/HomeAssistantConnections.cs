namespace Nocturne.API.Hubs;

/// <summary>
/// The live <see cref="HomeAssistantHub"/> connections of each Home Assistant instance, named by the
/// OAuth client its token was issued to.
/// </summary>
public sealed class HomeAssistantConnections : LiveConnections<string>;
