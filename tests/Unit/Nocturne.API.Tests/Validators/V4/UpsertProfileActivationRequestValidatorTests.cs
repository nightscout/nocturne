using FluentValidation.TestHelper;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

public class UpsertProfileActivationRequestValidatorTests
{
    private readonly UpsertProfileActivationRequestValidator _validator = new();

    private static UpsertProfileActivationRequest Valid() => new()
    {
        Timestamp = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero),
        DataSource = "trio",
        SyncIdentifier = "switch-1",
        BaseProfileName = "Weekday",
    };

    [Fact]
    public void A_plain_switch_passes() => _validator.TestValidate(Valid()).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void A_missing_timestamp_fails()
    {
        var request = Valid();
        request.Timestamp = default;
        _validator.TestValidate(request).ShouldHaveValidationErrorFor(x => x.Timestamp);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_switch_without_a_data_source_fails(string? dataSource)
    {
        var request = Valid();
        request.DataSource = dataSource;
        _validator.TestValidate(request).ShouldHaveValidationErrorFor(x => x.DataSource);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_switch_without_a_sync_identifier_fails(string? syncIdentifier)
    {
        var request = Valid();
        request.SyncIdentifier = syncIdentifier;
        _validator.TestValidate(request).ShouldHaveValidationErrorFor(x => x.SyncIdentifier);
    }

    [Fact]
    public void A_missing_profile_name_fails()
    {
        var request = Valid();
        request.BaseProfileName = "";
        _validator.TestValidate(request).ShouldHaveValidationErrorFor(x => x.BaseProfileName);
    }

    [Fact]
    public void An_effective_switch_with_a_length_fails()
    {
        var request = Valid();
        request.Phase = Nocturne.Core.Models.V4.ProfileActivationPhase.Effective;
        request.DurationMinutes = 30;
        _validator.TestValidate(request).ShouldHaveValidationErrorFor(x => x.DurationMinutes);
    }

    [Fact]
    public void A_name_longer_than_a_stored_profile_can_have_fails()
    {
        var request = Valid();
        request.BaseProfileName = new string('a', 101);
        _validator.TestValidate(request).ShouldHaveValidationErrorFor(x => x.BaseProfileName);
    }

    [Fact]
    public void An_entered_by_longer_than_its_column_fails()
    {
        var request = Valid();
        request.EnteredBy = new string('a', ColumnLengths.ProfileActivation.EnteredBy + 1);
        _validator.TestValidate(request).ShouldHaveValidationErrorFor(x => x.EnteredBy);
    }

    [Fact]
    public void The_bounds_a_recorded_switch_has_apply()
    {
        var request = Valid();
        request.Percentage = 251;
        request.TimeshiftHours = 24;
        request.DurationMinutes = 7 * 24 * 60 + 1;
        var result = _validator.TestValidate(request);
        result.ShouldHaveValidationErrorFor(x => x.Percentage);
        result.ShouldHaveValidationErrorFor(x => x.TimeshiftHours);
        result.ShouldHaveValidationErrorFor(x => x.DurationMinutes);
    }
}
