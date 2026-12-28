using System.Reflection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// A hold ends when the settings a sign-in is made of change (<see cref="ConnectorSignInHold.SignInKeys"/>),
/// so a connector that signs in with a setting the hold does not know would stay held on new credentials.
/// </summary>
public class ConnectorSignInKeysTests
{
    /// <summary>What a connector replaces itself, and the settings that name whose data or which client, not who signs in.</summary>
    private static readonly ConnectorPropertyKey[] NoSignIn =
    [
        ConnectorPropertyKey.RefreshToken,
        ConnectorPropertyKey.RefreshTokenUsername,
        ConnectorPropertyKey.ClientId,
        ConnectorPropertyKey.RealtimeUrl,
    ];

    [Fact]
    public void EverySecretRequiredSettingAndAddressOfAConnector_IsPartOfItsSignIn()
    {
        var settings = ConnectorAssemblies.Load()
            .SelectMany(assembly => assembly.LoadableTypes())
            .Where(type => !type.IsAbstract && typeof(BaseConnectorConfiguration).IsAssignableFrom(type))
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(property => (Type: type, Setting: property.GetCustomAttribute<ConnectorPropertyAttribute>())))
            .Where(s => s.Setting is { } setting
                && (setting.Secret || setting.Required || setting.Format == "uri"
                    || setting.Key is ConnectorPropertyKey.Server or ConnectorPropertyKey.Region))
            .ToList();

        settings.Select(s => s.Type.Name).Should().Contain(["DexcomConnectorConfiguration", "NocturneRemoteConnectorConfiguration"]);
        settings.Where(s => !ConnectorSignInHold.SignInKeys.Contains(s.Setting!.Key) && !NoSignIn.Contains(s.Setting.Key))
            .Select(s => $"{s.Type.Name}.{s.Setting!.GetKeyName()}")
            .Should().BeEmpty("a setting the source judges belongs in ConnectorSignInHold.SignInKeys");
    }

    /// <summary>
    /// Tidepool answers a fault of its identity server as it answers a wrong password, and no wrong-password
    /// answer of Tandem or MyLife is on record. A vendor leaves this list when its refusal is.
    /// </summary>
    [Fact]
    public void OnlyTheseConnectorsCannotProveARefusal() =>
        ConnectorAssemblies.Load()
            .SelectMany(assembly => assembly.LoadableTypes())
            .Select(type => type.GetCustomAttribute<ConnectorRegistrationAttribute>(inherit: false))
            .Where(registration => registration is { RefusalIsUnproven: true })
            .Select(registration => registration!.ConnectorName)
            .Should().BeEquivalentTo(["Tidepool", "Tandem", "MyLife"]);
}
