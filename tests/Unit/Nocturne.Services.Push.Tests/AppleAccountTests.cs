using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Nocturne.Services.Push.Contracts;
using Xunit;

namespace Nocturne.Services.Push.Tests;

[Trait("Category", "Unit")]
public class AppleAccountTests : PushServiceTest
{
    [Fact]
    public async Task Without_any_setting_the_service_starts_healthy_and_refuses()
    {
        var service = await StartAsync(new Dictionary<string, string?>());

        (await service.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await service.GetAsync("/alive")).StatusCode.Should().Be(HttpStatusCode.OK);
        using var response = await service.PostAsJsonAsync(PushRoutes.Push, Widget());
        await RefusalAsync(response, HttpStatusCode.Unauthorized);
        Logs.Logger.Warnings.Should().HaveCount(3, "it says that callers, an Apple key and apps are missing");
    }

    [Theory]
    [InlineData("Push:Apple:TeamId", null)]
    [InlineData("Push:Apple:KeyId", "")]
    [InlineData("Push:Apple:PrivateKey", null)]
    [InlineData("Push:Apple:PrivateKey", "not a key")]
    [InlineData("Push:Apple:PrivateKeyFile", "/no/such/file.p8")]
    public async Task Without_a_usable_Apple_key_a_caller_learns_that_the_service_cannot_send(string setting, string? value)
    {
        var service = await StartAsync(Settings((setting, value)));

        using var response = await service.PostAsJsonAsync(PushRoutes.Push, Widget());

        (await RefusalAsync(response, HttpStatusCode.ServiceUnavailable)).Should().Be(PushRefusals.NotConfigured);
        (await service.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        Logs.Logger.Warnings.Should().Contain(line => line.Contains("no Apple key"));
        Apple.Connections.Should().Be(0);
    }

    [Fact]
    public async Task Without_an_allowed_app_every_push_is_refused()
    {
        var service = await StartAsync(Settings(("Push:Apple:AppIds:0", "")));

        using var response = await service.PostAsJsonAsync(PushRoutes.Push, Widget());

        (await RefusalAsync(response, HttpStatusCode.Forbidden)).Should().Be(PushRefusals.UnknownApp);
        Logs.Logger.Warnings.Should().Contain(line => line.Contains("No app is allowed"));
    }

    [Fact]
    public async Task The_Apple_key_can_be_a_mounted_file()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, ApplePem);
            var service = await StartAsync(Settings(("Push:Apple:PrivateKey", null), ("Push:Apple:PrivateKeyFile", file)));

            (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task The_Apple_key_can_be_on_one_line_as_an_environment_file_needs_it()
    {
        var service = await StartAsync(Settings(("Push:Apple:PrivateKey", ApplePem.ReplaceLineEndings(""))));

        (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted);
    }
}
