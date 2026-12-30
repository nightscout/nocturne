using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Extensions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// V1/V3 record identifiers must be 24-char hex Mongo ObjectIds — AAPS validates every id with
/// <c>isObjectId()</c> and crashes (NumberFormatException) on a UUID. The conversion must be
/// deterministic (stable across syncs) and reversible to a uuid range for lookup.
/// </summary>
[Trait("Category", "Unit")]
public class MongoObjectIdTests
{
    [Fact]
    public void FromGuid_IsFirst24HexOfCanonicalForm_AndIsObjectId()
    {
        var id = Guid.Parse("0192abcd-ef01-7123-8456-789abcdef012");

        var oid = MongoObjectId.FromGuid(id);

        oid.Length.Should().Be(24);
        MongoObjectId.IsObjectId(oid).Should().BeTrue();
        id.ToString("N").Should().StartWith(oid);
    }

    [Fact]
    public void FromGuid_IsDeterministic()
    {
        var id = Guid.NewGuid();
        MongoObjectId.FromGuid(id).Should().Be(MongoObjectId.FromGuid(id));
    }

    [Theory]
    [InlineData("0192abcdef01712384560000", true, true)]
    [InlineData("507f1f77bcf86cd799439011", true, true)]
    [InlineData("0192ABCDEF01712384560000", false, true)]
    [InlineData("507F1f77bcf86cD799439011", false, true)]
    [InlineData("0192abcd-ef01-7123-8456-789abcdef012", false, false)]
    [InlineData("507f1f77bcf86cd79943901", false, false)]
    [InlineData("507f1f77bcf86cd7994390111", false, false)]
    [InlineData("0192abcdef01712384560000abcdef012", false, false)]
    [InlineData("507f1f77bcf86cd79943901g", false, false)]
    [InlineData("507F1F77BCF86CD79943901G", false, false)]
    [InlineData("syn-abc", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void ObjectIdForms_HoldTheirCaseRule(string? value, bool strict, bool anyCase)
    {
        MongoObjectId.IsObjectId(value).Should().Be(strict);
        MongoObjectId.IsObjectIdAnyCase(value).Should().Be(anyCase);
    }

    [Fact]
    public void Coerce_PassesThroughRealObjectId()
    {
        MongoObjectId.Coerce("507f1f77bcf86cd799439011").Should().Be("507f1f77bcf86cd799439011");
    }

    [Fact]
    public void Coerce_ConvertsGuidToObjectId()
    {
        var id = Guid.Parse("0192abcd-ef01-7123-8456-789abcdef012");
        MongoObjectId.Coerce(id.ToString()).Should().Be(MongoObjectId.FromGuid(id));
    }

    [Fact]
    public void Coerce_HashesArbitraryLegacyStringToObjectId()
    {
        var result = MongoObjectId.Coerce("syn-not-a-uuid");
        MongoObjectId.IsObjectId(result).Should().BeTrue();
        // deterministic
        MongoObjectId.Coerce("syn-not-a-uuid").Should().Be(result);
    }

    [Fact]
    public void Coerce_LeavesNullAndEmptyUnchanged()
    {
        MongoObjectId.Coerce(null).Should().BeNull();
        MongoObjectId.Coerce("").Should().Be("");
    }

    [Fact]
    public void TryGetGuidPrefixRange_BracketsTheSourceGuid()
    {
        var id = Guid.Parse("0192abcd-ef01-7123-8456-789abcdef012");
        var oid = MongoObjectId.FromGuid(id);

        MongoObjectId.TryGetGuidPrefixRange(oid, out var low, out var high).Should().BeTrue();

        // The source UUID's canonical form starts with the objectId, so it sits within
        // [oid+00000000, oid+ffffffff] under hex-string (Postgres uuid) ordering.
        id.ToString("N").Should().StartWith(oid);
        low.ToString("N").Should().Be(oid + "00000000");
        high.ToString("N").Should().Be(oid + "ffffffff");
    }

    [Fact]
    public void TryGetGuidPrefixRange_RejectsNonObjectId()
    {
        MongoObjectId.TryGetGuidPrefixRange("not-an-oid", out _, out _).Should().BeFalse();
        MongoObjectId.TryGetGuidPrefixRange(Guid.NewGuid().ToString(), out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Treatment_SerializesIdAndIdentifierAsObjectId()
    {
        var id = Guid.Parse("0192abcd-ef01-7123-8456-789abcdef012");
        var treatment = new Treatment { Id = id.ToString(), EventType = "Note" };

        var json = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(treatment));

        var expected = MongoObjectId.FromGuid(id);
        json.GetProperty("_id").GetString().Should().Be(expected);
        json.GetProperty("identifier").GetString().Should().Be(expected);
    }

    [Fact]
    public void Treatment_PreservesRealObjectIdOnWire()
    {
        var treatment = new Treatment { Id = "507f1f77bcf86cd799439011", EventType = "Note" };
        var json = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(treatment));
        json.GetProperty("_id").GetString().Should().Be("507f1f77bcf86cd799439011");
    }

    [Fact]
    public void EntryV3Response_SerializesIdentifierAsObjectId()
    {
        var id = Guid.Parse("0192abcd-ef01-7123-8456-789abcdef012");
        var entry = new Entry { Id = id.ToString(), Mills = 1711454400000, Sgv = 120 };

        var json = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(entry.ToV3Response()));

        var expected = MongoObjectId.FromGuid(id);
        json.GetProperty("_id").GetString().Should().Be(expected);
        json.GetProperty("identifier").GetString().Should().Be(expected);
    }

    [Fact]
    public void TryGetOwnIdRange_ACanonicalUuidNamesOnlyThatUuid()
    {
        var id = Guid.Parse("0192abcd-ef01-7123-8456-789abcdef012");

        MongoObjectId.TryGetOwnIdRange(id.ToString(), out var low, out var high).Should().BeTrue();

        low.Should().Be(id);
        high.Should().Be(id);
    }

    [Fact]
    public void TryGetOwnIdRange_TheUuidPrefixNamesTheRangeHoldingTheUuid()
    {
        var id = Guid.Parse("0192abcd-ef01-7123-8456-789abcdef012");

        MongoObjectId.TryGetOwnIdRange(MongoObjectId.FromGuid(id), out var low, out var high).Should().BeTrue();

        low.Should().Be(Guid.Parse("0192abcd-ef01-7123-8456-789a00000000"));
        high.Should().Be(Guid.Parse("0192abcd-ef01-7123-8456-789affffffff"));
        (id >= low && id <= high).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("dexcom_7f3c2a91")]
    [InlineData("0192ABCD-EF01-7123-8456-789ABCDEF012")]
    [InlineData("0192abcdef0171238456789abcdef012")]
    [InlineData("{0192abcd-ef01-7123-8456-789abcdef012}")]
    [InlineData("507f1f77bcf80cd799439011")]
    public void TryGetOwnIdRange_NamesNothingForAnIdNocturneNeverPutsOnTheWire(string? id)
    {
        MongoObjectId.TryGetOwnIdRange(id, out _, out _).Should().BeFalse();
    }

    /// <summary>
    /// The shape filter ahead of a uuid range lookup: an id <see cref="MongoObjectId.FromGuid"/>
    /// produced always passes, and it rejects ids whose version or variant position a UUID could not
    /// hold, as well as anything that is not an ObjectId at all.
    /// </summary>
    [Theory]
    [InlineData("0198c2a41f3b7c2d9e556a1b", true)] // v7 uuid prefix, variant 9
    [InlineData("0192abcdef0171238456789a", true)] // v7, variant 8
    [InlineData("0192abcdef014123b456789a", true)] // v4, variant b
    [InlineData("0192abcdef010123a456789a", false)] // version nibble 0
    [InlineData("0192abcdef019123a456789a", false)] // version nibble 9
    [InlineData("0192abcdef0171237456789a", false)] // variant 7 (NCS)
    [InlineData("0192abcdef017123c456789a", false)] // variant c (Microsoft)
    [InlineData("0192ABCDEF0171238456789A", false)] // uppercase is not an ObjectId
    [InlineData("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsGuidPrefixShaped_AcceptsOnlyTheUuidPrefixShape(string? value, bool expected)
    {
        MongoObjectId.IsGuidPrefixShaped(value).Should().Be(expected);
    }

    [Fact]
    public void IsStoredRowId_HoldsForTheIdOfARowAndForNoOther()
    {
        for (var i = 0; i < 50; i++)
            MongoObjectId.IsStoredRowId(MongoObjectId.FromGuid(Guid.CreateVersion7())).Should().BeTrue();
        MongoObjectId.IsStoredRowId(Guid.CreateVersion7().ToString()).Should().BeTrue();
        MongoObjectId.IsStoredRowId(Guid.NewGuid().ToString()).Should().BeFalse();
        MongoObjectId.IsStoredRowId(MongoObjectId.NewObjectId()).Should().BeFalse();
        MongoObjectId.IsStoredRowId("6a0000000000700080000001").Should().BeFalse("it begins with the seconds of a MongoDB driver");
        MongoObjectId.IsStoredRowId("01a2a9d3801f4adc8c3ebd37").Should().BeFalse("it is of a version 4 uuid");
        MongoObjectId.IsStoredRowId("tandem_boluscalc_7").Should().BeFalse();
        MongoObjectId.IsStoredRowId(null).Should().BeFalse();
    }

    [Fact]
    public void IsGuidPrefixShaped_HoldsForEveryFromGuidResult()
    {
        for (var i = 0; i < 64; i++)
        {
            MongoObjectId.IsGuidPrefixShaped(MongoObjectId.FromGuid(Guid.CreateVersion7())).Should().BeTrue();
            MongoObjectId.IsGuidPrefixShaped(MongoObjectId.FromGuid(Guid.NewGuid())).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("5f0c1e2d3a4b5c6d7e8f9a0b")]
    [InlineData("5F0C1E2D3A4B5C6D7E8F9A0B")]
    [InlineData("an-id-of-another-shape")]
    public void NewRowId_IsAFreshUuidServedAndFoundAsTheUploadedId(string id)
    {
        var row = MongoObjectId.NewRowId(id);

        MongoObjectId.FromGuid(row).Should().BeEquivalentTo(MongoObjectId.Coerce(id));
        MongoObjectId.NewRowId(id).Should().NotBe(row);
        MongoObjectId.TryGetUploadedIdRange(id, out var low, out var high).Should().BeTrue();
        row.CompareTo(low).Should().BeGreaterThanOrEqualTo(0);
        row.CompareTo(high).Should().BeLessThanOrEqualTo(0);
    }

    [Fact]
    public void NewObjectId_IsAFreshObjectIdTheWirePassesThrough()
    {
        var ids = Enumerable.Range(0, 64).Select(_ => MongoObjectId.NewObjectId()).ToList();

        ids.Should().OnlyContain(id => MongoObjectId.IsObjectId(id));
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().OnlyContain(id => MongoObjectId.Coerce(id) == id);
    }

    [Fact]
    public void NewObjectId_IsNotGuidPrefixShaped()
    {
        for (var i = 0; i < 64; i++)
        {
            var id = MongoObjectId.NewObjectId();
            MongoObjectId.IsGuidPrefixShaped(id).Should().BeFalse();
            MongoObjectId.TryGetOwnIdRange(id, out _, out _).Should().BeFalse();
        }
    }

    [Fact]
    public void Derive_IsThe24HexSha256PrefixWithTheVersionNibbleZeroed()
    {
        MongoObjectId.Derive("nocturne").Should().Be("fcb1f6100676008c94f1a3eb");
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("")]
    [InlineData("v3/profile\0" + "2024-09-30T00:00:00.000Z\0Default")]
    public void Derive_IsAnObjectIdTheWirePassesThroughAndNamesNoUuid(string key)
    {
        var id = MongoObjectId.Derive(key);

        MongoObjectId.IsObjectId(id).Should().BeTrue();
        MongoObjectId.Coerce(id).Should().Be(id);
        MongoObjectId.IsGuidPrefixShaped(id).Should().BeFalse();
        MongoObjectId.Derive(key).Should().Be(id);
    }

    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static string MadeAt(DateTimeOffset at, string rest = "aabbccddee000001") => $"{at.ToUnixTimeSeconds():x8}{rest}";

    [Fact]
    public void IsOlder_OrdersByTheSecondThenByTheRest_InEitherCase()
    {
        var first = MadeAt(Now.AddSeconds(-2), "ffffffffffffffff");
        var second = MadeAt(Now.AddSeconds(-1));
        var third = MadeAt(Now.AddSeconds(-1), "aabbccddee000002");

        MongoObjectId.IsOlder(first, second, Now).Should().BeTrue();
        MongoObjectId.IsOlder(second, first, Now).Should().BeFalse();
        MongoObjectId.IsOlder(second, third, Now).Should().BeTrue();
        MongoObjectId.IsOlder(second.ToUpperInvariant(), third, Now).Should().BeTrue();
        MongoObjectId.IsOlder(third, second.ToUpperInvariant(), Now).Should().BeFalse();
        MongoObjectId.IsOlder(second, second.ToUpperInvariant(), Now).Should().BeFalse();

        var last = MadeAt(Now.AddSeconds(-1), "ffffffffffffffff").ToUpperInvariant();
        MongoObjectId.IsOlder(last, third, Now).Should().BeFalse();
        MongoObjectId.IsOlder(third, last, Now).Should().BeTrue();
    }

    public static TheoryData<string?> NotMadeByMongoDb() =>
    [
        null, "", "sync-1", "0190a5c2-7b1e-7c3d-8e4f-5a6b7c8d9e0f", MongoObjectId.NewObjectId(),
        MongoObjectId.FromGuid(Guid.CreateVersion7()), MadeAt(new(2008, 12, 31, 0, 0, 0, TimeSpan.Zero)), MadeAt(Now.AddDays(2)),
    ];

    [Theory]
    [MemberData(nameof(NotMadeByMongoDb))]
    public void IsOlder_IsFalseBothWays_ForAnIdThatDoesNotSayWhenItWasMade(string? id)
    {
        var made = MadeAt(Now);

        MongoObjectId.IsOlder(id, made, Now).Should().BeFalse();
        MongoObjectId.IsOlder(made, id, Now).Should().BeFalse();
    }

    [Theory]
    [InlineData("pump-history-42")]
    [InlineData("5F1A2B3C4D5E6F7A8B9C0D1E")]
    [InlineData("0190a5c2-7b1e-0c3d-8e4f-5a6b7c8d9e0f")]
    [InlineData("{0190a5c2-7b1e-7c3d-8e4f-5a6b7c8d9e0f}")]
    public void HashOf_IsTheWireIdOfAnIdItDoesNotTurnBackInto(string id) =>
        MongoObjectId.HashOf(id).Should().Be(MongoObjectId.Coerce(id));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("65a1b2c3d4e5f60718293a4b")]
    [InlineData("0190a5c2-7b1e-7c3d-8e4f-5a6b7c8d9e0f")]
    [InlineData("0190A5C27B1E7C3D8E4F5A6B7C8D9E0F")]
    public void HashOf_IsNoneForAnIdFoundWithoutIt(string? id) => MongoObjectId.HashOf(id).Should().BeNull();
}
