using System.Text.Json;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.API.Tests.TestDoubles;

namespace Nocturne.API.Tests.Services.Platform.InstanceKey;

[Trait("Category", "Unit")]
public class SecretMapTests
{
    private static readonly string Map = JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["url"] = MarkingSecrets.Mark + "https://mine.example/s3cr3t",
        ["realtimeUrl"] = "previous-key:https://live.example",
    });

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    public void A_column_holding_no_map_parses_to_none_and_every_ciphertext_of_it_decrypts(string? json)
    {
        SecretMap.Parse(json).Should().BeEmpty();
        new MarkingSecrets().DecryptsEvery(json).Should().BeTrue();
    }

    [Fact]
    public void DecryptEach_gives_each_plaintext_and_null_for_a_ciphertext_that_does_not_decrypt()
    {
        new MarkingSecrets().DecryptEach(Map).Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["url"] = "https://mine.example/s3cr3t",
            ["realtimeUrl"] = null,
        });
    }

    [Fact]
    public void DecryptsEvery_is_false_when_one_ciphertext_does_not_decrypt()
    {
        var encryption = new MarkingSecrets();

        encryption.DecryptsEvery(Map).Should().BeFalse();
        encryption.DecryptsEvery(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + "https://mine.example/s3cr3t",
        })).Should().BeTrue();
    }

    [Fact]
    public void Without_encryption_no_ciphertext_decrypts()
    {
        new MarkingSecrets(configured: false).DecryptsEvery(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + "https://mine.example/s3cr3t",
        })).Should().BeFalse();
    }
}
