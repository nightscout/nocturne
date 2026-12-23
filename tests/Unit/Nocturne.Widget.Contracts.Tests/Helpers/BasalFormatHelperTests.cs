using System.Globalization;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Widget;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Widget.Contracts.Helpers;
using Nocturne.Widget.Contracts.Tests.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Helpers;

[Trait("Category", "Unit")]
public class BasalFormatHelperTests
{
    [Theory]
    [InlineData(BasalDeliveryOrigin.Algorithm, 1.125, "Temp basal 1.125 U/h")]
    [InlineData(BasalDeliveryOrigin.Manual, 0.025, "Temp basal 0.025 U/h")]
    [InlineData(BasalDeliveryOrigin.ExtendedBolus, 2.0, "Temp basal 2 U/h")]
    [InlineData(BasalDeliveryOrigin.Algorithm, 0.0, "Temp basal 0 U/h")]
    [InlineData(BasalDeliveryOrigin.Scheduled, 0.8, "Basal 0.8 U/h")]
    [InlineData(BasalDeliveryOrigin.Inferred, 0.8, "Basal 0.8 U/h")]
    [InlineData(BasalDeliveryOrigin.Suspended, 0.0, "Suspended 0 U/h")]
    public async Task The_label_names_what_runs_and_the_rate_keeps_its_digits(
        BasalDeliveryOrigin origin, double rate, string shown)
    {
        (await FormatAsync(origin, rate)).Should().Be(shown);
    }

    [Theory]
    [InlineData(BasalDeliveryOrigin.Inferred, "")]
    [InlineData(BasalDeliveryOrigin.Algorithm, "Temp basal 0.8 U/h")]
    public async Task A_long_acting_dose_hides_the_schedules_rate_only(BasalDeliveryOrigin origin, string shown)
    {
        (await FormatAsync(origin, 0.8, new V4BasalInjectionStatus { Units = 12 })).Should().Be(shown);
    }

    [Fact]
    public async Task A_basal_past_its_end_is_not_shown()
    {
        (await FormatAsync(BasalDeliveryOrigin.Algorithm, 1.2, holdsForSeconds: -1)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_basal_is_not_shown()
    {
        BasalFormatHelper.FormatNow(null).Should().BeEmpty();

        await using var h = new LiveSummaryHarness();
        (await FormatAsync(h)).Should().BeEmpty();
    }

    private static async Task<string> FormatAsync(
        BasalDeliveryOrigin origin, double rate, V4BasalInjectionStatus? injection = null, int holdsForSeconds = 60)
    {
        await using var h = new LiveSummaryHarness();
        h.Source.Basal = new V4BasalStatus
        {
            Origin = origin,
            Rate = rate,
            HoldsUntilMills = h.Clock.GetUtcNow().AddSeconds(holdsForSeconds).ToUnixTimeMilliseconds(),
        };
        h.Source.BasalInjection = injection;
        return await FormatAsync(h);
    }

    private static async Task<string> FormatAsync(LiveSummaryHarness h)
    {
        h.Live.Start();
        await Eventually.UntilAsync("the read", () => h.Live.LastRead is not null);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        return BasalFormatHelper.FormatNow(h.Live.LastRead!.Latest);
    }
}
