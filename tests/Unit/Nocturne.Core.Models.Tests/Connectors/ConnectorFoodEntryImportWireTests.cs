using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests.Connectors;

/// <summary>
/// A client posts imports, and a stored meal name lets an inferred time overwrite the stored one, so a
/// request cannot carry it.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorFoodEntryImportWireTests
{
    [Fact]
    public void AStoredMealNameIsNeitherReadNorWritten()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        JsonSerializer.Deserialize<ConnectorFoodEntryImport>("""{"storedMealName":"Dinner"}""", options)!
            .StoredMealName.Should().BeNull();
        JsonSerializer.Serialize(new ConnectorFoodEntryImport { StoredMealName = "Dinner" }, options)
            .Should().NotContain("Dinner");
    }
}
