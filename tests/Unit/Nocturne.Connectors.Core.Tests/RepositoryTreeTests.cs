using FluentAssertions;
using Xunit;

namespace Nocturne.Connectors.Core.Tests;

[Trait("Category", "Guard")]
public class RepositoryTreeTests
{
    [Fact]
    public void TheScanSeesTheConnectorSources()
    {
        RepositoryTree.ConnectorSources().Should().HaveCountGreaterThan(100,
            "finding almost no files means the scan lost the source tree rather than that the tree is clean");
    }

    [Fact]
    public void TheScanLeavesBuildOutputOut()
    {
        var separator = Path.DirectorySeparatorChar;

        RepositoryTree.ConnectorSources().Should().NotContain(file =>
            file.Contains($"{separator}obj{separator}") || file.Contains($"{separator}bin{separator}"));
    }
}
