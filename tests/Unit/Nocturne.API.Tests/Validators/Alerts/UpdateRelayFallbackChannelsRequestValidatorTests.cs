using FluentAssertions;
using FluentValidation.TestHelper;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Validators.Alerts;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Validators.Alerts;

[Trait("Category", "Unit")]
public class UpdateRelayFallbackChannelsRequestValidatorTests
{
    private readonly UpdateRelayFallbackChannelsRequestValidator _validator = new();

    private static UpdateRelayFallbackChannelsRequest With(params (ChannelType Type, string Destination)[] channels) => new()
    {
        Channels = [.. channels.Select(c => new RelayFallbackChannelDto { ChannelType = c.Type, Destination = c.Destination })],
    };

    [Fact]
    public void No_channels_is_valid_and_means_the_owners_in_app()
    {
        _validator.TestValidate(With()).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void Each_kind_a_fallback_may_use_is_valid_with_a_destination_of_its_kind()
    {
        _validator.TestValidate(With(
                (ChannelType.InApp, Guid.NewGuid().ToString()),
                (ChannelType.Webhook, "https://example.test/hook"),
                (ChannelType.ResendEmail, "carer@example.test"),
                (ChannelType.DiscordChannel, "1234567890123456789")))
            .ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(ChannelType.Webhook, "https://example.test/hook", 256, true)]
    [InlineData(ChannelType.Webhook, "https://example.test/hook", 257, false)]
    [InlineData(ChannelType.ResendEmail, "carer@example.test", 0, true)]
    [InlineData(ChannelType.ResendEmail, "carer@example.test", 1, false)]
    public void Only_a_webhook_has_a_signing_secret_and_of_a_limited_size(ChannelType type, string destination, int length, bool valid)
    {
        var request = With((type, destination));
        request.Channels[0].Secret = new string('s', length);

        _validator.TestValidate(request).IsValid.Should().Be(valid);
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void The_size_of_a_secret_is_counted_in_bytes(int length, bool valid)
    {
        var request = With((ChannelType.Webhook, "https://example.test/hook"));
        request.Channels[0].Secret = new string('\u00e9', length);

        _validator.TestValidate(request).IsValid.Should().Be(valid);
    }

    [Theory]
    [InlineData(ChannelType.InApp, "not-a-member")]
    [InlineData(ChannelType.Webhook, "ftp://example.test/hook")]
    [InlineData(ChannelType.ResendEmail, "not an address")]
    [InlineData(ChannelType.DiscordChannel, "general")]
    [InlineData(ChannelType.WebPush, "anything")]
    [InlineData(ChannelType.Webhook, "")]
    [InlineData(ChannelType.DiscordChannel, null)]
    public void A_destination_of_the_wrong_kind_or_a_kind_no_fallback_uses_is_refused(ChannelType type, string? destination)
    {
        _validator.TestValidate(With((type, destination!))).IsValid.Should().BeFalse();
    }

    [Fact]
    public void One_destination_set_twice_is_refused()
    {
        const string url = "https://example.test/hook";

        _validator.TestValidate(With((ChannelType.Webhook, url), (ChannelType.Webhook, url + " "))).IsValid.Should().BeFalse();
        _validator.TestValidate(With((ChannelType.Webhook, url), (ChannelType.Webhook, url + "/2"))).IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_null_list_is_refused_once()
    {
        _validator.Validate(new UpdateRelayFallbackChannelsRequest { Channels = null! })
            .Errors.Should().ContainSingle().Which.PropertyName.Should().Be("Channels");
    }

    [Fact]
    public void More_than_five_channels_are_refused()
    {
        var six = Enumerable.Range(0, 6).Select(_ => (ChannelType.InApp, Guid.NewGuid().ToString())).ToArray();

        _validator.TestValidate(With(six)).ShouldHaveValidationErrorFor(x => x.Channels);
    }
}
