using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>A pulled food states its unknown fields, also that it has none, so one removed upstream is removed here.</summary>
public class NightscoutFoodFieldsTests
{
    [Fact]
    public async Task APulledFoodStatesEveryUnknownFieldItHas()
    {
        var storing = new StoringConnectorPublisher();
        List<Food> published = [];
        var metadata = new Mock<IMetadataPublisher>();
        metadata
            .Setup(m => m.PublishFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<Food> sent, string _, WriteOrigin _, CancellationToken _) => published.AddRange(sent))
            .ReturnsAsync(true);
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Metadata).Returns(metadata.Object);
        publisher.Setup(p => p.State).Returns(storing.State);
        publisher.Setup(p => p.Copied).Returns(storing.Copied);
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());
        var site = new RecordingHttpMessageHandler
        {
            Respond = uri => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    uri.AbsolutePath.EndsWith("food.json", StringComparison.Ordinal)
                        ? """[{"_id":"5f8d0c1e8a7b4c3d9e5f0001","name":"Oats","app":"AAPS"},{"_id":"5f8d0c1e8a7b4c3d9e5f0002","name":"Rice"}]"""
                        : "[]",
                    Encoding.UTF8, "application/json"),
            },
        };

        var result = await new NightscoutConnectorService(
                new HttpClient(site),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                new RecordLookups(),
                SettableTenantAccessor.Resolved(),
                publisher: publisher.Object, timeProvider: TimeProvider.System)
            .SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Food] },
                new NightscoutConnectorConfiguration { Url = "https://nscout.example.com/", ApiSecret = "a-secret-value" },
                CancellationToken.None);

        result.Success.Should().BeTrue(result.Message);
        var foods = published.ToDictionary(food => food.Name);
        foods["Oats"].ExtensionData.Should().ContainKey("app");
        foods["Rice"].ExtensionData.Should().NotBeNull().And.BeEmpty();
        foods.Values.Should().OnlyContain(food => food.IsWholeDocument);
    }

    /// <summary>A pull and an import read an amount that is no number as one the food does not state, never as 0.</summary>
    [Theory]
    [InlineData("0", true)]
    [InlineData("\"0\"", true)]
    [InlineData("null", false)]
    [InlineData("\"\"", false)]
    [InlineData("\"45g\"", false)]
    public void AnAmountThatCannotBeReadIsNotStated(string sent, bool stated)
    {
        var document = JsonSerializer.Deserialize<JsonElement>(
            $$"""{"_id":"5f8d0c1e8a7b4c3d9e5f0001","name":"Oats","carbs":{{sent}},"foods":[{"name":"A","portion":{{sent}} }]}""");

        var food = new NightscoutDocumentReader<Food>().Read([document]).Documents.Single();

        food.Carbs.Should().Be(0);
        Food.Amounts.Any(a => a.Get(food) is not null).Should().Be(stated);
        QuickPickFood.Amounts.Any(a => a.Get(food.Foods!.Single()) is not null).Should().Be(stated);
    }
}
