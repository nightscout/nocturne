using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// A food or a profile is saved onto the document of its id, created there when it is not
/// held, so an uploader's re-send of a pulled one changes it rather than adding a second.
/// </summary>
[Trait("Category", "Unit")]
public class NightscoutUpsertWriteBackSinkTests
{
    private const string Id = "65a1b2c3d4e5f60718293a4b";

    [Fact]
    public async Task Created_foods_with_an_id_are_each_put_and_the_rest_posted()
    {
        var upstream = new HeldUpstream();
        var sink = new NightscoutFoodWriteBackSink(
            upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Mock.Of<IWriteBackSentIds<Food>>(), NullLogger<NightscoutFoodWriteBackSink>.Instance);

        await sink.OnCreatedAsync([new Food { Id = Id, Name = "Porridge" }, new Food { Id = "local-1", Name = "Apple" }, new Food { Name = "Pear" }]);

        upstream.Requests.Should().Equal("POST /api/v1/food", "PUT /api/v1/food", "PUT /api/v1/food");
        upstream.Bodies[0].AsArray().Select(f => (string?)f!["name"]).Should().Equal("Pear");
        ((string?)upstream.Bodies[1]["_id"]).Should().Be(Id);
        ((string?)upstream.Bodies[1]["name"]).Should().Be("Porridge");
        ((string?)upstream.Bodies[2]["_id"]).Should().Be(MongoObjectId.Coerce("local-1"));
        ((string?)upstream.Bodies[2]["identifier"]).Should().Be("local-1");
    }

    [Theory]
    [InlineData(Id, "PUT")]
    [InlineData("local-1", "PUT")]
    [InlineData(null, "POST")]
    public async Task A_created_profile_is_put_when_it_has_an_id(string? id, string method)
    {
        var upstream = new HeldUpstream();
        var sink = new NightscoutProfileWriteBackSink(
            upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Mock.Of<IWriteBackSentIds<Profile>>(), NullLogger<NightscoutProfileWriteBackSink>.Instance);

        await sink.OnCreatedAsync(new Profile { Id = id, DefaultProfile = "Default" });

        upstream.Requests.Should().Equal($"{method} /api/v1/profile");
    }

    /// <summary>The next pull would read an amount sent as 0 as one the source states.</summary>
    [Theory]
    [InlineData(Id)]
    [InlineData("local-1")]
    public async Task A_food_is_sent_with_the_zeros_it_states_and_no_other(string id)
    {
        var upstream = new HeldUpstream();
        var sink = new NightscoutFoodWriteBackSink(
            upstream.Client, upstream.Configuration, upstream.Breaker, Mock.Of<ITenantAccessor>(), Mock.Of<IWriteBackSentIds<Food>>(), NullLogger<NightscoutFoodWriteBackSink>.Instance);

        await sink.OnCreatedAsync(new Food { Id = id, Name = "Water", Carbs = 0, Foods = [new QuickPickFood { Name = "Ice", Portion = 0 }] });

        var sent = upstream.Bodies.Single().AsObject();
        ((double?)sent["carbs"]).Should().Be(0);
        sent.ContainsKey("fat").Should().BeFalse();
        ((double?)sent["foods"]![0]!["portion"]).Should().Be(0);
        sent["foods"]![0]!.AsObject().ContainsKey("carbs").Should().BeFalse();
    }
}
