using FluentValidation.TestHelper;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Validators.V4;

public class TempBasalRequestValidatorOriginTests
{
    private const TempBasalOrigin Undefined = (TempBasalOrigin)99;

    [Fact]
    public void Create_undefined_origin_fails()
    {
        var request = new CreateTempBasalRequest { Timestamp = DateTimeOffset.UtcNow, Rate = 1, Origin = Undefined };

        new CreateTempBasalRequestValidator().TestValidate(request).ShouldHaveValidationErrorFor(x => x.Origin);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TempBasalOrigin.Manual)]
    [InlineData(TempBasalOrigin.ExtendedBolus)]
    public void Create_omitted_or_defined_origin_passes(TempBasalOrigin? origin)
    {
        var request = new CreateTempBasalRequest { Timestamp = DateTimeOffset.UtcNow, Rate = 1, Origin = origin };

        new CreateTempBasalRequestValidator().TestValidate(request).ShouldNotHaveValidationErrorFor(x => x.Origin);
    }

    [Fact]
    public void Update_undefined_origin_fails()
    {
        var request = new UpdateTempBasalRequest { Timestamp = DateTimeOffset.UtcNow, Rate = 1, Origin = Undefined };

        new UpdateTempBasalRequestValidator().TestValidate(request).ShouldHaveValidationErrorFor(x => x.Origin);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TempBasalOrigin.Superbolus)]
    public void Update_omitted_or_defined_origin_passes(TempBasalOrigin? origin)
    {
        var request = new UpdateTempBasalRequest { Timestamp = DateTimeOffset.UtcNow, Rate = 1, Origin = origin };

        new UpdateTempBasalRequestValidator().TestValidate(request).ShouldNotHaveValidationErrorFor(x => x.Origin);
    }
}
