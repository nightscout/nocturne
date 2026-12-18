using FluentAssertions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Connectors.Core.Tests;

public class ConnectorWriteBackPausesExtensionsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private static IConnectorWriteBackPauses Store(ConnectorWriteBackPause? pause)
    {
        var store = new Mock<IConnectorWriteBackPauses>();
        store.Setup(s => s.Get("Nightscout", Tenant)).Returns(pause);
        return store.Object;
    }

    [Fact]
    public void TheFirstStoreHoldingAPause_Wins()
    {
        IConnectorWriteBackPauses[] stores =
        [
            Store(null),
            Store(ConnectorWriteBackPause.ApiSecretRefused),
            Store(ConnectorWriteBackPause.NeedsApiSecret),
        ];

        stores.Get("Nightscout", Tenant).Should().Be(ConnectorWriteBackPause.ApiSecretRefused);
    }

    [Fact]
    public void NoStoreHoldingAPause_ReadsAsNone()
    {
        IConnectorWriteBackPauses[] stores = [Store(null), Store(null)];

        stores.Get("Nightscout", Tenant).Should().BeNull();
        Array.Empty<IConnectorWriteBackPauses>().Get("Nightscout", Tenant).Should().BeNull();
    }

    [Fact]
    public void AnotherConnectorOrTenant_IsNotReadAsPaused()
    {
        IConnectorWriteBackPauses[] stores = [Store(ConnectorWriteBackPause.NeedsApiSecret)];

        stores.Get("Dexcom", Tenant).Should().BeNull();
        stores.Get("Nightscout", Guid.NewGuid()).Should().BeNull();
    }
}
