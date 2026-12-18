using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Configuration;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Configuration;

/// <summary>A document is identified by its <c>identifier</c> before its <c>_id</c>, as Nightscout identifies it.</summary>
[Trait("Category", "Unit")]
public class NightscoutJsonBodyIdentifierTests
{
    private static string? IdOf(string json) =>
        NightscoutJsonBody.ReadObject<Profile>(
            JsonDocument.Parse(json).RootElement, (profile, identifier) => profile.Id = identifier)!.Id;

    [Fact]
    public void A_string_identifier_wins_over_the_id() =>
        IdOf("""{"_id":"a","identifier":"b"}""").Should().Be("b");

    [Fact]
    public void An_identifier_names_a_document_with_no_id() =>
        IdOf("""{"identifier":"b"}""").Should().Be("b");

    [Theory]
    [InlineData("""{"_id":"a","identifier":" "}""")]
    [InlineData("""{"_id":"a","identifier":""}""")]
    [InlineData("""{"_id":"a","identifier":5}""")]
    [InlineData("""{"_id":"a","identifier":null}""")]
    [InlineData("""{"_id":"a"}""")]
    public void Any_other_identifier_keeps_the_id(string json) =>
        IdOf(json).Should().Be("a");

    [Fact]
    public void A_null_document_reads_as_none() =>
        NightscoutJsonBody.ReadObject<Profile>(
            JsonDocument.Parse("null").RootElement, (profile, identifier) => profile.Id = identifier).Should().BeNull();
}
