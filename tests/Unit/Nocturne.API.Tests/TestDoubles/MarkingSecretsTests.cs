namespace Nocturne.API.Tests.TestDoubles;

[Trait("Category", "Unit")]
public class MarkingSecretsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Empty_ciphertext_decrypts_to_empty_as_in_the_real_service(string? ciphertext)
    {
        var secrets = new MarkingSecrets();

        secrets.TryDecrypt(ciphertext, out var plaintext).Should().BeTrue();
        plaintext.Should().BeEmpty();
        secrets.CanDecrypt(ciphertext).Should().BeTrue();
        secrets.Decrypt(ciphertext!).Should().BeEmpty();
    }

    [Fact]
    public void Another_mark_does_not_decrypt()
    {
        var secrets = new MarkingSecrets();

        secrets.TryDecrypt("previous-key:x", out var plaintext).Should().BeFalse();
        plaintext.Should().BeNull();
        secrets.CanDecrypt("previous-key:x").Should().BeFalse();
        var decrypt = () => secrets.Decrypt("previous-key:x");
        decrypt.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Not_configured_decrypts_nothing_not_even_empty()
    {
        var secrets = new MarkingSecrets(configured: false);

        secrets.TryDecrypt("", out _).Should().BeFalse();
        secrets.CanDecrypt(MarkingSecrets.Mark + "x").Should().BeFalse();
        var decrypt = () => secrets.Decrypt("");
        decrypt.Should().Throw<SecretEncryptionNotConfiguredException>();
    }
}
