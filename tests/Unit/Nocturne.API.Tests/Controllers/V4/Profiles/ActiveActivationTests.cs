using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

[Trait("Category", "Unit")]
public class ActiveActivationTests
{
    private readonly Mock<IProfileActivationResolver> _resolver = new();

    private ProfileActivationsController Controller() =>
        new(Mock.Of<IProfileActivationRepository>(), _resolver.Object, null!, null!);

    [Fact]
    public async Task AnswersOkWithANullActivationWhenTheStoresDefaultApplies()
    {
        _resolver
            .Setup(r => r.GetAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResolvedProfileActivation?)null);

        var result = await Controller().GetActiveActivation();

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<ActiveProfileActivationResponse>().Which.Activation.Should().BeNull();
    }

    [Fact]
    public async Task AnswersTheActivationInForce()
    {
        var id = Guid.CreateVersion7();
        _resolver
            .Setup(r => r.GetAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProfileActivation(
                new ProfileActivation { Id = id, BaseProfileName = "Default", Percentage = 110 },
                "Default (110%)", ProfileScheduleSource.CustomizedSnapshot, null, null));

        var result = await Controller().GetActiveActivation();

        var activation = result.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<ActiveProfileActivationResponse>().Which.Activation;
        activation.Should().NotBeNull();
        activation!.Id.Should().Be(id);
        activation.Percentage.Should().Be(110);
    }
}
