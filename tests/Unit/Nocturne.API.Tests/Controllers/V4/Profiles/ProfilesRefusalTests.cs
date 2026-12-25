using Microsoft.AspNetCore.Http;
using Moq;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

[Trait("Category", "Unit")]
public class ProfilesRefusalTests
{
    [Fact]
    public async Task ProfileActivations_FromAfterTo_IsABadRequestProblem()
    {
        var controller = new ProfileActivationsController(
            Mock.Of<IProfileActivationRepository>(), Mock.Of<IProfileActivationResolver>(), null!, null!);

        var result = await controller.GetActivations(
            from: new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc),
            to: new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest, detail: "from must not be after to");
    }

    [Theory]
    [InlineData("Raw")]
    [InlineData("5")]
    [InlineData("0")]
    [InlineData("Smoothed,Unsmoothed")]
    public async Task GlucoseProcessingPreference_UnknownValue_IsABadRequestProblem_AndStoresNothing(string value)
    {
        var provider = new Mock<IGlucoseProcessingConfigProvider>();
        var controller = new GlucoseProcessingSettingsController(provider.Object);

        var result = await controller.SetPreference(
            new SetGlucoseProcessingPreferenceRequest { PreferredGlucoseProcessing = value });

        result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        provider.Verify(
            p => p.SetPreferredProcessingAsync(It.IsAny<GlucoseProcessing?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
