using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.HomeAssistant.Configurations;

[ConnectorRegistration(
    "HomeAssistant",
    ServiceNames.HomeAssistantConnector,
    "HOME_ASSISTANT",
    "ConnectSource.HomeAssistant",
    DataSources.HomeAssistantConnector,
    "home-assistant",
    ConnectorCategory.Sync,
    "Connect with the Nocturne integration for Home Assistant",
    "Home Assistant",
    Manufacturer = null, Relay = false,
    LegacyEnvironmentPrefix = "HOMEASSISTANT"
)]
public class HomeAssistantConnectorConfiguration : BaseConnectorConfiguration
{
    public HomeAssistantConnectorConfiguration()
    {
        ConnectSource = ConnectSource.HomeAssistant;
    }
}
