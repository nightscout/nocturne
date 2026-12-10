using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.Twiist.Tests.Services;

/// <summary>A tenant's stored connector secrets, recording each document a connector saves.</summary>
internal sealed class TwiistSecretStore
{
    private readonly Mock<IConnectorConfigurationService> _service = new();

    public TwiistSecretStore(Dictionary<string, string> secrets)
    {
        _service.Setup(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Dictionary<string, string>(secrets));
        _service.Setup(s => s.SaveRuntimeSecretsAsync(
                It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Dictionary<string, string> saved, CancellationToken _) =>
            {
                Saved.Add(new Dictionary<string, string>(saved));
                secrets.Clear();
                foreach (var (key, value) in saved)
                    secrets[key] = value;
            })
            .Returns(Task.CompletedTask);
    }

    public IConnectorConfigurationService Service => _service.Object;

    public List<Dictionary<string, string>> Saved { get; } = [];

    public void Down() => _service.Setup(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
        .ThrowsAsync(new ConnectorStoreUnavailableException("down", new IOException()));
}
