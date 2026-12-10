using FluentValidation.TestHelper;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Validators.V4;

namespace Nocturne.API.Tests.Validators.V4;

[Trait("Category", "Unit")]
public class UpsertTimezoneEntryRequestValidatorTests
{
    private readonly UpsertTimezoneEntryRequestValidator _validator = new();

    private static UpsertTimezoneEntryRequest Request(DateTime effectiveFrom, string timezone = "Australia/Sydney") =>
        new(null, effectiveFrom, timezone);

    [Theory]
    [InlineData("Australia/Sydney")]
    [InlineData("AUS Eastern Standard Time")]
    [InlineData("UTC")]
    public void A_timezone_the_zone_history_reads_passes(string timezone) =>
        _validator.TestValidate(Request(new DateTime(2026, 6, 10, 18, 0, 0), timezone)).ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData("Not/AZone")]
    [InlineData("")]
    public void A_timezone_that_names_no_zone_is_refused(string timezone) =>
        _validator.TestValidate(Request(new DateTime(2026, 6, 10, 18, 0, 0), timezone)).ShouldHaveValidationErrorFor(x => x.Timezone);

    [Theory]
    [InlineData(1900, 1, 1)]
    [InlineData(2200, 12, 31)]
    [InlineData(1, 1, 1)]
    public void A_start_from_1900_to_2200_or_the_first_instant_passes(int year, int month, int day) =>
        _validator.TestValidate(Request(new DateTime(year, month, day))).ShouldNotHaveValidationErrorFor(x => x.EffectiveFrom);

    [Theory]
    [InlineData(1899, 12, 31)]
    [InlineData(2201, 1, 1)]
    [InlineData(1, 1, 2)]
    [InlineData(9999, 12, 31)]
    public void A_start_before_1900_or_after_2200_is_refused(int year, int month, int day) =>
        _validator.TestValidate(Request(new DateTime(year, month, day))).ShouldHaveValidationErrorFor(x => x.EffectiveFrom);
}
