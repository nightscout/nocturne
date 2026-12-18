using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services;

[Trait("Category", "Unit")]
public sealed class PlatformSettingsStoredSecretsTests : IDisposable
{
    private readonly NocturneDbContext db = new(new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly SecretEncryptionService encryption = new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["INSTANCE_KEY"] = "test-instance-key" }).Build(), NullLogger<SecretEncryptionService>.Instance);

    public void Dispose() => db.Dispose();

    private async Task<PlatformSettingsService> ServiceHoldingAsync(string encryptedJson)
    {
        db.PlatformSettings.Add(new PlatformSettingsEntity { Category = "slack", Enabled = true, EncryptedJson = encryptedJson });
        await db.SaveChangesAsync();
        return new PlatformSettingsService(
            new TestNocturneDbContextFactory(db), encryption,
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example" }));
    }

    private async Task<PlatformCredentials?> CredentialsOfAsync(string encryptedJson) =>
        await (await ServiceHoldingAsync(encryptedJson)).GetCredentialsAsync("slack");

    private async Task<PlatformCredentials> AllCredentialsOfAsync(string encryptedJson) =>
        (await (await ServiceHoldingAsync(encryptedJson)).GetAllDecryptedAsync()).Single();

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task A_stored_column_holding_no_map_reads_as_no_fields(string json)
    {
        (await CredentialsOfAsync(json))!.Fields.Should().BeEmpty();
    }

    [Fact]
    public async Task A_null_value_and_an_entry_that_does_not_decrypt_read_as_empty_and_the_rest_decrypt()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["botToken"] = encryption.Encrypt("xoxb-1"),
            ["signingSecret"] = null,
            ["other"] = "not a ciphertext",
        });

        (await CredentialsOfAsync(json))!.Fields.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["botToken"] = "xoxb-1",
            ["signingSecret"] = "",
            ["other"] = "",
        });
    }

    [Fact]
    public async Task A_stored_column_that_is_not_a_map_of_strings_throws()
    {
        var read = () => CredentialsOfAsync("[1]");

        await read.Should().ThrowAsync<JsonException>();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task GetAllDecrypted_reads_a_column_holding_no_map_as_no_fields(string json)
    {
        (await AllCredentialsOfAsync(json)).Fields.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAllDecrypted_reads_a_null_value_and_an_undecryptable_entry_as_empty()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["botToken"] = encryption.Encrypt("xoxb-1"),
            ["signingSecret"] = null,
            ["other"] = "not a ciphertext",
        });

        (await AllCredentialsOfAsync(json)).Fields.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["botToken"] = "xoxb-1",
            ["signingSecret"] = "",
            ["other"] = "",
        });
    }

    [Fact]
    public async Task GetAllDecrypted_throws_for_a_column_that_is_not_a_map_of_strings()
    {
        var read = () => AllCredentialsOfAsync("[1]");

        await read.Should().ThrowAsync<JsonException>();
    }
}
