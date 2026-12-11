namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The connector services and publishers reach the data tables through repository contracts: no file
/// under <see cref="Folders"/> names a context, the context factory, an entity namespace or the
/// Infrastructure.Data query extensions. This is the per-folder form of #3103 that
/// <see cref="HostPersistenceGuardTests"/>, which guards by concept, cannot express.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ConnectorServicesPersistenceGuardTests
{
    private static readonly string[] Folders =
    [
        "src/API/Nocturne.API/Services/Connectors",
        "src/API/Nocturne.API/Services/ConnectorPublishing",
    ];

    private static readonly string[] Forbidden =
    [
        "NocturneDbContext",
        "INocturneDbContextFactory",
        "Infrastructure.Data.Entities",
        "Infrastructure.Data.Extensions",
    ];

    [Fact]
    public void NoConnectorServiceFileNamesTheDataLayer()
    {
        var namers = Folders.SelectMany(RepoSources.Under)
            .SelectMany(file => Forbidden
                .Where(file.Text.Contains)
                .Select(term => $"{file.Path}({term})"))
            .ToList();

        namers.Should().BeEmpty("a connector service reaches the data tables through a repository contract");
    }
}
