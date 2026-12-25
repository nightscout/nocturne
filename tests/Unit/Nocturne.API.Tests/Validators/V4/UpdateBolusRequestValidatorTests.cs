using FluentValidation.TestHelper;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

public class UpdateBolusRequestValidatorTests
{
    private readonly UpdateBolusRequestValidator _validator = new();

    private static UpdateBolusRequest ValidRequest() => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        Insulin = 2.5,
    };

    [Fact]
    public void Valid_request_passes()
    {
        var result = _validator.TestValidate(ValidRequest());
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void Default_timestamp_fails()
    {
        var request = ValidRequest();
        request.Timestamp = default;
        var result = _validator.TestValidate(request);
        result.ShouldHaveValidationErrorFor(x => x.Timestamp);
    }

    [Fact]
    public void Negative_insulin_fails()
    {
        var request = ValidRequest();
        request.Insulin = -1;
        var result = _validator.TestValidate(request);
        result.ShouldHaveValidationErrorFor(x => x.Insulin);
    }

    [Fact]
    public void Negative_duration_fails()
    {
        var request = ValidRequest();
        request.Duration = -1;
        var result = _validator.TestValidate(request);
        result.ShouldHaveValidationErrorFor(x => x.Duration);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0d, true)]
    [InlineData(2.5, true)]
    [InlineData(-0.1, false)]
    [InlineData(2.6, false)]
    public void The_part_given_at_once_is_from_0_to_the_insulin(double? immediate, bool valid)
    {
        var request = ValidRequest();
        request.ImmediateInsulin = immediate;
        _validator.TestValidate(request).IsValid.Should().Be(valid);
    }

    [Fact]
    public void Empty_CorrelationId_fails()
    {
        var request = ValidRequest();
        request.CorrelationId = Guid.Empty;
        var result = _validator.TestValidate(request);
        result.ShouldHaveValidationErrorFor(x => x.CorrelationId);
    }

    [Fact]
    public void Null_CorrelationId_passes()
    {
        var request = ValidRequest();
        request.CorrelationId = null;
        var result = _validator.TestValidate(request);
        result.ShouldNotHaveValidationErrorFor(x => x.CorrelationId);
    }
}
