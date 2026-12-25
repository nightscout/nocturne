using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
/// A tenant's stored connector secrets behind a mocked <see cref="IConnectorConfigurationService"/>. A run's
/// write lands only over the secrets it read, as the real service has it.
/// </summary>
public sealed class ConnectorSecretStore
{
    /// <param name="secrets">What is stored; null when the connector has no configuration.</param>
    /// <param name="service">The mock to set up, when a test sets up more of it.</param>
    public ConnectorSecretStore(
        Dictionary<string, string>? secrets, Mock<IConnectorConfigurationService>? service = null)
    {
        Current = secrets;
        Mock = service ?? new Mock<IConnectorConfigurationService>();
        Mock.Setup(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Dictionary<string, string>(Current ?? []));
        Mock.Setup(s => s.SaveRuntimeSecretsAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlyDictionary<string, string> read, Dictionary<string, string> secrets, CancellationToken ct) =>
            {
                OnRuntimeSave?.Invoke(ct);
                return Task.FromResult(Write(read, secrets));
            });
    }

    public Mock<IConnectorConfigurationService> Mock { get; }

    public IConnectorConfigurationService Service => Mock.Object;

    /// <summary>What is stored now; null when the connector has no configuration. A test sets it as a person's save does.</summary>
    public Dictionary<string, string>? Current { get; set; }

    /// <summary>Each document a run changed the store to.</summary>
    public List<Dictionary<string, string>> Saved { get; } = [];

    /// <summary>Runs before each write of a run, to fail it or to save something first.</summary>
    public Action<CancellationToken>? OnRuntimeSave { get; set; }

    public void Down() => OnRuntimeSave = _ => throw new ConnectorStoreUnavailableException("down", new IOException());

    /// <summary><paramref name="config"/> as a run holds it that has just read these secrets.</summary>
    public TConfig ReadInto<TConfig>(TConfig config)
        where TConfig : BaseConnectorConfiguration
    {
        config.HoldStoredSecrets(Current ?? []);
        return config;
    }

    private bool Write(IReadOnlyDictionary<string, string> read, Dictionary<string, string> secrets)
    {
        if (Current is null)
            return false;
        if (Same(Current, secrets))
            return true;
        if (!Same(Current, read))
            return false;

        Current = new Dictionary<string, string>(secrets);
        Saved.Add(new Dictionary<string, string>(secrets));
        return true;
    }

    private static bool Same(IReadOnlyDictionary<string, string> one, IReadOnlyDictionary<string, string> other) =>
        one.Count == other.Count && one.All(s => other.GetValueOrDefault(s.Key) == s.Value);
}
