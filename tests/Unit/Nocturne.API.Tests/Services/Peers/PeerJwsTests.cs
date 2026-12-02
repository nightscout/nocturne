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

    [Theory]
    [InlineData("""{"alg":"none","kid":"k","typ":"test+jwt"}""")]
    [InlineData("""{"alg":"HS256","kid":"k","typ":"test+jwt"}""")]
    [InlineData("""{"alg":"ES256","typ":"test+jwt"}""")]
    [InlineData("""{"alg":"ES256","kid":"k","typ":"another+jwt"}""")]
    [InlineData("null")]
    [InlineData("not json")]
    public void AHeaderThatIsNotOursIsNotRead(string header)
    {
        var compact = string.Join('.',
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header)),
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"text":"hello"}""")),
            Base64Url.EncodeToString(new byte[64]));

        PeerJws.TryRead<Note>(compact, Type, out _).Should().BeFalse();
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
        PeerJws.IsValid(key with { Kid = other.Kid }).Should().BeFalse("the id must be the key's own thumbprint");
        PeerJws.IsValid(Named(key with { X = "!!!" })).Should().BeFalse();
        PeerJws.IsValid(Named(key with { X = Base64Url.EncodeToString(new byte[16]) })).Should().BeFalse();
        PeerJws.IsValid(Named(key with { Y = other.Y })).Should().BeFalse("the point is not on the curve");
    }

    /// <summary>The key under the id its own coordinates give, so only the coordinates are at fault.</summary>
    private static PeerJwk Named(PeerJwk key) => key with
    {
        Kid = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $$"""{"crv":"P-256","kty":"EC","x":"{{key.X}}","y":"{{key.Y}}"}"""))),
    };
}
