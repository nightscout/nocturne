using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using FluentAssertions;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

public class PeerJwsTests
{
    private const string Type = "test+jwt";

    private sealed record Note
    {
        [JsonPropertyName("text")]
        public string Text { get; init; } = string.Empty;
    }

    [Fact]
    public void AGeneratedKeyIsValidAndItsIdIsItsRfc7638Thumbprint()
    {
        var (privateKey, publicKey) = PeerJws.GenerateKey();

        var canonical = $$"""{"crv":"P-256","kty":"EC","x":"{{publicKey.X}}","y":"{{publicKey.Y}}"}""";
        publicKey.Kid.Should().Be(Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
        publicKey.Should().BeEquivalentTo(new { Kty = "EC", Crv = "P-256", Alg = "ES256", Use = "sig" });
        PeerJws.IsValid(publicKey).Should().BeTrue();
        PeerJws.PublicKeyOf(privateKey).Should().Be(publicKey);
    }

    [Fact]
    public void ASignatureVerifiesUnderItsKeyAndUnderNoOther()
    {
        var (privateKey, publicKey) = PeerJws.GenerateKey();
        var (_, another) = PeerJws.GenerateKey();

        var compact = PeerJws.Sign(privateKey, publicKey.Kid, Type, new Note { Text = "hello" });

        PeerJws.TryRead<Note>(compact, Type, out var parsed).Should().BeTrue();
        parsed!.KeyId.Should().Be(publicKey.Kid);
        parsed.Payload.Text.Should().Be("hello");
        PeerJws.Verify(publicKey, parsed).Should().BeTrue();
        PeerJws.Verify(another, parsed).Should().BeFalse("the header names another key");
        PeerJws.Verify(another with { Kid = publicKey.Kid }, parsed).Should().BeFalse();
    }

    [Fact]
    public void AStandardVerifierAcceptsTheSignature()
    {
        var (privateKey, publicKey) = PeerJws.GenerateKey();
        var parts = PeerJws.Sign(privateKey, publicKey.Kid, Type, new Note { Text = "hello" }).Split('.');

        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Base64Url.DecodeFromChars(publicKey.X), Y = Base64Url.DecodeFromChars(publicKey.Y) },
        });

        Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[0]))
            .Should().Be($$"""{"alg":"ES256","kid":"{{publicKey.Kid}}","typ":"test+jwt"}""");
        ecdsa.VerifyData(
                Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
                Base64Url.DecodeFromChars(parts[2]),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            .Should().BeTrue();
    }

    [Fact]
    public void AChangedPayloadNoLongerVerifies()
    {
        var (privateKey, publicKey) = PeerJws.GenerateKey();
        var parts = PeerJws.Sign(privateKey, publicKey.Kid, Type, new Note { Text = "hello" }).Split('.');
        var forged = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"text":"goodbye"}"""));

        PeerJws.TryRead<Note>($"{parts[0]}.{forged}.{parts[2]}", Type, out var parsed).Should().BeTrue();

        PeerJws.Verify(publicKey, parsed!).Should().BeFalse();
    }

    /// <summary>A header as JSON, <c>KID</c> standing for a key id of the right shape.</summary>
    [Theory]
    [InlineData("""{"alg":"ES256","kid":"KID","typ":"test+jwt"}""", true)]
    [InlineData("""{"alg":"none","kid":"KID","typ":"test+jwt"}""", false)]
    [InlineData("""{"alg":"HS256","kid":"KID","typ":"test+jwt"}""", false)]
    [InlineData("""{"alg":"ES256","typ":"test+jwt"}""", false)]
    [InlineData("""{"alg":"ES256","kid":"k","typ":"test+jwt"}""", false)]
    [InlineData("""{"alg":"ES256","kid":"KIDKID","typ":"test+jwt"}""", false)]
    [InlineData("""{"alg":"ES256","kid":"KID=","typ":"test+jwt"}""", false)]
    [InlineData("""{"alg":"ES256","kid":"KID","typ":"another+jwt"}""", false)]
    [InlineData("null", false)]
    [InlineData("not json", false)]
    public void OnlyAHeaderThatIsOursAndNamesAKeyByAKeyIdIsRead(string header, bool read)
    {
        var compact = string.Join('.',
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header.Replace("KID", PeerJws.GenerateKey().PublicKey.Kid))),
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"text":"hello"}""")),
            Base64Url.EncodeToString(new byte[64]));

        PeerJws.TryRead<Note>(compact, Type, out _).Should().Be(read);
    }

    [Fact]
    public void WhatIsNotACompactJwsIsNotRead()
    {
        var (privateKey, publicKey) = PeerJws.GenerateKey();
        var parts = PeerJws.Sign(privateKey, publicKey.Kid, Type, new Note { Text = "hello" }).Split('.');

        PeerJws.TryRead<Note>(null, Type, out _).Should().BeFalse();
        PeerJws.TryRead<Note>("", Type, out _).Should().BeFalse();
        PeerJws.TryRead<Note>($"{parts[0]}.{parts[1]}", Type, out _).Should().BeFalse();
        PeerJws.TryRead<Note>($"{parts[0]}.!!!.{parts[2]}", Type, out _).Should().BeFalse();
        PeerJws.TryRead<Note>($"{parts[0]}.{parts[1]}.{Base64Url.EncodeToString(new byte[63])}", Type, out _)
            .Should().BeFalse("an ES256 signature is 64 bytes");
        PeerJws.TryRead<Note>($"{parts[0]}.{Base64Url.EncodeToString("null"u8)}.{parts[2]}", Type, out _)
            .Should().BeFalse();
        PeerJws.TryRead<Note>(new string('a', PeerJws.MaxCompactLength + 1), Type, out _).Should().BeFalse();
    }

    [Fact]
    public void AKeyThatIsNotAP256SigningKeyNamedByItsThumbprintIsNotValid()
    {
        var (_, key) = PeerJws.GenerateKey();
        var (_, other) = PeerJws.GenerateKey();

        PeerJws.IsValid(null).Should().BeFalse();
        PeerJws.IsValid(key with { Kty = "RSA" }).Should().BeFalse();
        PeerJws.IsValid(key with { Crv = "P-384" }).Should().BeFalse();
        PeerJws.IsValid(key with { Alg = "ES384" }).Should().BeFalse();
        PeerJws.IsValid(key with { Use = "enc" }).Should().BeFalse();
        PeerJws.IsValid(key with { Use = new string('s', 4000) }).Should().BeFalse("a key is stored as it was written");
        PeerJws.IsValid(key with { Use = null! }).Should().BeFalse();
        PeerJws.IsValid(key with { Use = "" }).Should().BeTrue("a key need not say what it is for");
        PeerJws.IsValid(key with { Kid = other.Kid }).Should().BeFalse("the id must be the key's own thumbprint");
        PeerJws.IsValid(Named(key with { X = "!!!" })).Should().BeFalse();
        PeerJws.IsValid(Named(key with { X = Base64Url.EncodeToString(new byte[16]) })).Should().BeFalse();
        PeerJws.IsValid(Named(key with { Y = other.Y })).Should().BeFalse("the point is not on the curve");
    }

    [Fact]
    public void AKeyOrASignatureWrittenAnotherWayThanItsBytesEncodeToIsRefused()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var (privateKey, key) = PeerJws.GenerateKey();
        var parts = PeerJws.Sign(privateKey, key.Kid, Type, new Note { Text = "hello" }).Split('.');
        // 32 bytes end on a character that carries four bits; the two bits left over are zero.
        var strayBits = key.X[..^1] + alphabet[alphabet.IndexOf(key.X[^1]) | 1];

        PeerJws.IsValid(Named(key with { X = key.X + "=" })).Should().BeFalse("padding makes a second way to write the key");
        PeerJws.IsValid(Named(key with { X = " " + key.X })).Should().BeFalse();
        PeerJws.IsValid(Named(key with { X = strayBits })).Should().BeFalse("one key would have two thumbprints");
        PeerJws.IsValid(Named(key with { Y = key.Y + "=" })).Should().BeFalse();
        PeerJws.IsValid(key with { X = null! }).Should().BeFalse();

        PeerJws.TryRead<Note>($"{parts[0]}.{parts[1]}.{parts[2]}==", Type, out _).Should().BeFalse();
        PeerJws.TryRead<Note>($"{parts[0]}.{parts[1]}.{parts[2]}", Type, out _).Should().BeTrue();
    }

    [Fact]
    public void AMemberNamedTwiceOrAHeaderMemberThatIsNotOursIsNotRead()
    {
        var (privateKey, key) = PeerJws.GenerateKey();
        var header = $$"""{"alg":"ES256","kid":"{{key.Kid}}","typ":"test+jwt"}""";

        PeerJws.TryRead<Note>(Compact(privateKey, header, """{"text":"hello"}"""), Type, out var parsed).Should().BeTrue();
        PeerJws.Verify(key, parsed!).Should().BeTrue();

        PeerJws.TryRead<Note>(Compact(privateKey, header, """{"text":"hello","text":"goodbye"}"""), Type, out _)
            .Should().BeFalse("two readers could each take a different one");
        PeerJws.TryRead<Note>(Compact(privateKey, header.Insert(1, "\"alg\":\"ES256\","), """{"text":"hello"}"""), Type, out _)
            .Should().BeFalse();
        PeerJws.TryRead<Note>(Compact(privateKey, header.Replace("}", ",\"crit\":[\"exp\"]}"), """{"text":"hello"}"""), Type, out _)
            .Should().BeFalse("a header that asks for more than this reads is not read as if it had not");
        PeerJws.TryRead<Note>(Compact(privateKey, header, """{"text":"hello","more":1}"""), Type, out _)
            .Should().BeTrue("what a payload does with a member it does not have is the payload's to say");
    }

    /// <summary>A correctly signed compact JWS over exactly this header and payload text.</summary>
    private static string Compact(byte[] privateKey, string header, string payload)
    {
        var input = $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header))}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload))}";
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(privateKey, out _);
        return $"{input}.{Base64Url.EncodeToString(ecdsa.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256))}";
    }

    /// <summary>The key under the id its own coordinates give, so only the coordinates are at fault.</summary>
    private static PeerJwk Named(PeerJwk key) => key with
    {
        Kid = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $$"""{"crv":"P-256","kty":"EC","x":"{{key.X}}","y":"{{key.Y}}"}"""))),
    };
}
