using FluentValidation.TestHelper;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;

namespace Nocturne.API.Tests.Validators.V4;

[Trait("Category", "Unit")]
public class CreateTempBasalRequestValidatorRateTests
{
    [Theory]
    [InlineData(null, false, false)]
    [InlineData(-0.1, false, false)]
    [InlineData(0d, false, true)]
    [InlineData(1.5, false, true)]
    [InlineData(null, true, true)]
    public void OnlyACancelNeedsNoRate(double? rate, bool isCancel, bool valid)
    {
        var request = new CreateTempBasalRequest { Timestamp = DateTimeOffset.UtcNow, Rate = rate, IsCancel = isCancel };

        var result = new CreateTempBasalRequestValidator().TestValidate(request);

        if (valid)
            result.ShouldNotHaveAnyValidationErrors();
        else
            result.ShouldHaveValidationErrorFor(x => x.Rate);
    }
}
