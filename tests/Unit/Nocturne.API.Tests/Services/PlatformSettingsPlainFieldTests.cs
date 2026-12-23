using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services;

[Trait("Category", "Unit")]
public sealed class PlatformSettingsPlainFieldTests : IDisposable
{
    private readonly NocturneDbContext _db = new(new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => _db.Dispose();

    private PlatformSettingsService Service(string? instanceKey = "test-instance-key", string? baseDomain = "nocturne.example") => new(
        new TestNocturneDbContextFactory(_db),
        new SecretEncryptionService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["INSTANCE_KEY"] = instanceKey }).Build(),
            NullLogger<SecretEncryptionService>.Instance),
        Options.Create(new BaseDomainOptions { BaseDomain = baseDomain }));

    private static Dictionary<string, string> WhatsApp() => new()
    {
        ["accessToken"] = "secret-access",
        ["appSecret"] = "secret-app",
        ["phoneNumberId"] = "100000000000001",
        ["verifyToken"] = "secret-verify",
        ["alertTemplateName"] = "glucose_alert",
        ["alertTemplateLanguage"] = "en_US",
    };

    private static string? ValueOf(PlatformSettingsSummary? summary, string field) =>
        summary!.Fields.Single(f => f.Name == field).Value;

    [Fact]
    public void Only_the_fields_that_hold_no_secret_are_plain()
    {
        PlatformSettingsService.GetSchemas()
            .SelectMany(category => category.Value.Where(f => f.Plain).Select(f => $"{category.Key}.{f.Name}"))
            .Should().BeEquivalentTo(
                "google-health.clientId", "google-health.redirectUri",
                "discord.publicKey", "discord.applicationId",
                "whatsapp.phoneNumberId", "whatsapp.alertTemplateName", "whatsapp.alertTemplateLanguage",
                "resend.fromAddress", "resend.fromName");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_summary_returns_the_value_of_each_plain_field_and_of_no_secret(bool fromList)
    {
        var service = Service();
        (await service.UpsertAsync("whatsapp", true, WhatsApp())).Success.Should().BeTrue();

        var summary = fromList
            ? (await service.GetAllAsync()).Single(s => s.Category == "whatsapp")
            : await service.GetAsync("whatsapp");

        summary!.Fields.Where(f => f.Value is not null).ToDictionary(f => f.Name, f => f.Value)
            .Should().BeEquivalentTo(new Dictionary<string, string?>
            {
                ["phoneNumberId"] = "100000000000001",
                ["alertTemplateName"] = "glucose_alert",
                ["alertTemplateLanguage"] = "en_US",
            });
        JsonSerializer.Serialize(summary).Should().NotContain("secret-");
        summary.ConfiguredFields.Should().BeEquivalentTo(WhatsApp().Keys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task An_optional_plain_field_saved_blank_is_cleared_and_a_blank_secret_is_kept(string blank)
    {
        var service = Service();
        await service.UpsertAsync("whatsapp", true, WhatsApp());

        var result = await service.UpsertAsync("whatsapp", true, new()
        {
            ["accessToken"] = blank,
            ["alertTemplateName"] = blank,
        });

        result.Success.Should().BeTrue();
        var summary = await service.GetAsync("whatsapp");
        ValueOf(summary, "alertTemplateName").Should().BeNull();
        summary!.ConfiguredFields.Should().NotContain("alertTemplateName").And.Contain("accessToken");
        var stored = (await service.GetCredentialsAsync("whatsapp"))!.Fields;
        stored.Should().NotContainKey("alertTemplateName");
        stored["accessToken"].Should().Be("secret-access");
        stored["alertTemplateLanguage"].Should().Be("en_US", "a field left out keeps its value");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_required_plain_field_saved_blank_is_refused_and_keeps_its_value(bool enabled)
    {
        var service = Service();
        await service.UpsertAsync("whatsapp", true, WhatsApp());

        var (success, errors) = await service.UpsertAsync("whatsapp", enabled, new() { ["phoneNumberId"] = "" });

        success.Should().BeFalse();
        errors.Should().ContainSingle().Which.Key.Should().Be("phoneNumberId");
        ValueOf(await service.GetAsync("whatsapp"), "phoneNumberId").Should().Be("100000000000001");
    }

    [Fact]
    public async Task A_category_can_be_disabled_with_required_fields_left_out()
    {
        (await Service().UpsertAsync("whatsapp", false, new() { ["alertTemplateName"] = "glucose_alert" }))
            .Success.Should().BeTrue();
    }

    [Fact]
    public async Task A_blank_callback_url_takes_the_default_and_is_refused_where_there_is_none()
    {
        Dictionary<string, string> google = new()
        {
            ["clientId"] = "test.apps.googleusercontent.com",
            ["clientSecret"] = "secret-client",
            ["redirectUri"] = "https://other.example/api/v4/google-health/oauth/callback",
        };
        var service = Service();
        await service.UpsertAsync("google-health", true, google);
        ValueOf(await service.GetAsync("google-health"), "redirectUri").Should().Be(google["redirectUri"]);

        (await Service(baseDomain: null).UpsertAsync("google-health", true, new() { ["redirectUri"] = "" }))
            .Errors.Should().ContainKey("redirectUri");
        (await service.UpsertAsync("google-health", true, new() { ["redirectUri"] = "" })).Success.Should().BeTrue();

        ValueOf(await service.GetAsync("google-health"), "redirectUri")
            .Should().Be("https://nocturne.example/api/v4/google-health/oauth/callback");
    }

    [Fact]
    public async Task A_plain_value_is_saved_without_surrounding_space_and_a_secret_as_typed()
    {
        var service = Service();
        var fields = WhatsApp();
        fields["phoneNumberId"] = " 100000000000001 ";
        fields["accessToken"] = " secret-access ";

        await service.UpsertAsync("whatsapp", true, fields);

        var stored = (await service.GetCredentialsAsync("whatsapp"))!.Fields;
        stored["phoneNumberId"].Should().Be("100000000000001");
        stored["accessToken"].Should().Be(" secret-access ");
    }

    [Theory]
    [InlineData("another-instance-key")]
    [InlineData(null)]
    public async Task A_plain_value_that_cannot_be_decrypted_reads_as_none(string? keyNow)
    {
        await Service().UpsertAsync("whatsapp", true, WhatsApp());

        ValueOf(await Service(keyNow).GetAsync("whatsapp"), "alertTemplateName").Should().BeNull();
    }
}
