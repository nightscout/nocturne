using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4.PlatformAdmin;

[Trait("Category", "Unit")]
public sealed class PlatformSettingsControllerTests : IDisposable
{
    private readonly NocturneDbContext _db = new(new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private PlatformSettingsController Controller() => new(new PlatformSettingsService(
        new TestNocturneDbContextFactory(_db),
        new SecretEncryptionService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["INSTANCE_KEY"] = "test-instance-key" }).Build(),
            NullLogger<SecretEncryptionService>.Instance),
        Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example" })));

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_bad_client_id_is_a_400_validation_problem_keyed_by_the_field_with_the_code_the_tab_maps()
    {
        var result = await Controller().Upsert("google-health", new UpsertPlatformSettingsRequest(
            true, new() { ["clientId"] = "invalid", ["clientSecret"] = "test-client-secret" }));

        var problem = result.ShouldBeProblem(StatusCodes.Status400BadRequest)
            .Should().BeOfType<ValidationProblemDetails>().Subject;
        problem.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new KeyValuePair<string, string[]>("clientId", ["invalid_client_id"]));
        problem.ShouldSerializeTo("""
            {
              "title": "One or more validation errors occurred.",
              "status": 400,
              "errors": { "clientId": ["invalid_client_id"] }
            }
            """);
        (await _db.PlatformSettings.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_bad_callback_url_is_keyed_by_its_own_field()
    {
        var result = await Controller().Upsert("google-health", new UpsertPlatformSettingsRequest(
            true, new()
            {
                ["clientId"] = "test.apps.googleusercontent.com",
                ["clientSecret"] = "test-client-secret",
                ["redirectUri"] = "https://example.com/wrong-path",
            }));

        result.ShouldBeProblem(StatusCodes.Status400BadRequest)
            .Should().BeOfType<ValidationProblemDetails>().Subject
            .Errors["redirectUri"].Should().Equal("invalid_redirect_uri");
    }

    [Fact]
    public async Task Saving_credentials_without_an_instance_key_throws_the_secret_encryption_refusal()
    {
        var controller = new PlatformSettingsController(new PlatformSettingsService(
            new TestNocturneDbContextFactory(_db),
            new MarkingSecrets(configured: false),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example" })));

        var upsert = () => controller.Upsert("google-health", new UpsertPlatformSettingsRequest(
            true, new() { ["clientId"] = "test.apps.googleusercontent.com", ["clientSecret"] = "test-client-secret" }));

        await upsert.Should().ThrowAsync<SecretEncryptionNotConfiguredException>();
        (await _db.PlatformSettings.ToListAsync()).Should().BeEmpty();
    }
}
