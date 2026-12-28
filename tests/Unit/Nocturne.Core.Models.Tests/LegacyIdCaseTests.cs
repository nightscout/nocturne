using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class LegacyIdCaseTests
{
    private const string Dashed = "0B8E9F7A-1C2D-4E3F-8A9B-0C1D2E3F4A5B";
    private const string Dashless = "0B8E9F7A1C2D4E3F8A9B0C1D2E3F4A5B";

    public static TheoryData<string?, bool> Shapes => new()
    {
        { Dashed, true },
        { Dashed.ToLowerInvariant(), true },
        { "0b8e9f7a-1C2D-4e3f-8A9B-0c1d2e3f4a5b", true },
        { Dashless, true },
        { Dashless.ToLowerInvariant(), true },
        { "507F1F77BCF86CD799439011", false },
        { "507f1f77bcf86cd799439011", false },
        { "0B8E9F7A-1C2D-4E3F-8A9B-0C1D2E3F4A5G", false },
        { "0B8E9F7A1C2D-4E3F-8A9B-0C1D2E3F4A5B-", false },
        { "0B8E9F7A-1C2D-4E3F-8A9B0C1D2E3F4A5B", false },
        { Dashless + "\n", false },
        { "0B8E9F7A1C2D4E3F8A9B0C1D2E3F4A5G", false },
        { "MyUploader-ABC", false },
        { "", false },
        { null, false },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void TheSqlPatternAgreesWithTheShapeTest(string? id, bool uuidShaped)
    {
        LegacyIdCase.IsUuidShaped(id).Should().Be(uuidShaped);
        if (id is not null)
            PosixLike(id).Should().Be(uuidShaped, "the backfill finds in SQL what Stored changes");
    }

    [Theory]
    [InlineData(Dashed, "0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b")]
    [InlineData(Dashless, "0b8e9f7a1c2d4e3f8a9b0c1d2e3f4a5b")]
    [InlineData("507F1F77BCF86CD799439011", "507F1F77BCF86CD799439011")]
    [InlineData("MyUploader-ABC", "MyUploader-ABC")]
    [InlineData(null, null)]
    public void StoredLowerCasesOnlyAUuid(string? id, string? stored) =>
        LegacyIdCase.Stored(id).Should().Be(stored);

    [Fact]
    public void LookupFormsAsksForTheLowerAndUpperCaseOfAUuidAndForAnyOtherIdAsSent()
    {
        LegacyIdCase.LookupForms("0b8E9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b").Should().Equal(Dashed.ToLowerInvariant(), Dashed);
        LegacyIdCase.LookupForms("507F1F77BCF86CD799439011").Should().Equal("507F1F77BCF86CD799439011");
        LegacyIdCase.LookupForms([Dashed, Dashed.ToLowerInvariant(), "x"]).Should().Equal(Dashed.ToLowerInvariant(), Dashed, "x");
    }

    [Fact]
    public void AnUpstreamCopyIsNamedInAnyCaseOfAUuidAndOnlyExactlyOtherwise()
    {
        LegacyIdCase.NamesUpstream(Dashed, Dashed.ToLowerInvariant()).Should().BeTrue();
        LegacyIdCase.NamesUpstream(Dashed.ToLowerInvariant(), Dashed).Should().BeTrue();
        LegacyIdCase.NamesUpstream("MyUploader-ABC", "myuploader-abc").Should().BeFalse();
        LegacyIdCase.NamesUpstream(null, Dashed).Should().BeFalse();

        LegacyIdCase.UpstreamForms("0b8E9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b")
            .Should().Equal("0b8E9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b", Dashed.ToLowerInvariant(), Dashed);
        LegacyIdCase.UpstreamForms("MyUploader-ABC").Should().Equal("MyUploader-ABC");
    }

    [Fact]
    public void TheDocumentsAClientSendsHoldItsUuidIdInLowerCase()
    {
        JsonSerializer.Deserialize<Treatment>($$"""{"_id":"{{Dashed}}"}""")!.Id.Should().Be(Dashed.ToLowerInvariant());
        JsonSerializer.Deserialize<Entry>($$"""{"_id":"{{Dashless}}"}""")!.Id.Should().Be(Dashless.ToLowerInvariant());
        JsonSerializer.Deserialize<DeviceStatus>($$"""{"_id":"{{Dashed}}"}""")!.Id.Should().Be(Dashed.ToLowerInvariant());
        new Treatment { LegacyId = Dashed }.LegacyId.Should().Be(Dashed.ToLowerInvariant());
        new Bolus { LegacyId = Dashed }.LegacyId.Should().Be(Dashed.ToLowerInvariant());
        new TempBasal { LegacyId = Dashed }.LegacyId.Should().Be(Dashed.ToLowerInvariant());
        new StateSpan { OriginalId = Dashed }.OriginalId.Should().Be(Dashed.ToLowerInvariant());
        new Entry { UpstreamIdentifier = Dashed }.UpstreamIdentifier.Should().Be(Dashed.ToLowerInvariant());
        new Entry { UpstreamIdentifier = "MyUploader-ABC" }.UpstreamIdentifier.Should().Be("MyUploader-ABC");
        new Treatment { LegacyId = "MyUploader-ABC" }.LegacyId.Should().Be("MyUploader-ABC");
    }

    [Fact]
    public void AKeyDerivedFromAUuidIsBuiltFromItsLowerCaseAndLookedUpUnderBothCases()
    {
        PumpSuspensionSpanKeys.OfDeviceEvent(Dashed).Should().Be(PumpSuspensionSpanKeys.DeviceEventPrefix + Dashed.ToLowerInvariant());
        PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent(Dashed)).Should().Equal(
            PumpSuspensionSpanKeys.DeviceEventPrefix + Dashed.ToLowerInvariant(),
            PumpSuspensionSpanKeys.DeviceEventPrefix + Dashed);
        PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent("MyUploader-ABC"))
            .Should().Equal(PumpSuspensionSpanKeys.DeviceEventPrefix + "MyUploader-ABC");
        PumpSuspensionSpanKeys.LookupForms("pump-mode:x").Should().Equal("pump-mode:x");

        PreBolusSplit.CarbsId(Dashed).Should().Be(PreBolusSplit.CarbsId(Dashed.ToLowerInvariant()));
        PreBolusSplit.CarbsIdLookupForms(Dashed).Should().HaveCount(2).And.StartWith(PreBolusSplit.CarbsId(Dashed));
        PreBolusSplit.CarbsIdLookupForms("MyUploader-ABC").Should().Equal(PreBolusSplit.CarbsId("MyUploader-ABC"));

        var upperWriteBack = PreBolusSplit.WriteBackCarbsIdLookupForms(Dashed)[1];
        upperWriteBack.Should().NotBe(PreBolusSplit.WriteBackCarbsId(Dashed));
        PreBolusSplit.NamesWriteBackCarbs(upperWriteBack, Dashed.ToLowerInvariant()).Should().BeTrue();
        PreBolusSplit.NamesWriteBackCarbs(MongoObjectId.Coerce(upperWriteBack)!, Dashed).Should().BeTrue();
        PreBolusSplit.NamesWriteBackCarbs(PreBolusSplit.WriteBackCarbsId("other"), Dashed).Should().BeFalse();
    }

    [Theory]
    [InlineData("pump-suspended-tx:" + Dashed, true)]
    [InlineData(Dashed, true)]
    [InlineData("pump-suspended-tx:MyUploader-ABC", false)]
    [InlineData("pump-mode:" + Dashed, false)]
    public void TheDerivedPatternFindsAUuidBehindItsPrefixOrBare(string key, bool matches) =>
        PosixLike(key, LegacyIdCase.UuidShapedPatternAfter(PumpSuspensionSpanKeys.DeviceEventPrefix)).Should().Be(matches);

    [Theory]
    [InlineData(Dashed + ":Default", "0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b:Default")]
    [InlineData(Dashed + ":Weekday-ABC:Night", "0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b:Weekday-ABC:Night")]
    [InlineData(Dashless + ":", "0b8e9f7a1c2d4e3f8a9b0c1d2e3f4a5b:")]
    [InlineData(Dashed, "0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b")]
    [InlineData("507F1F77BCF86CD799439011:Default", "507F1F77BCF86CD799439011:Default")]
    [InlineData("MyUploader-ABC:Default", "MyUploader-ABC:Default")]
    [InlineData(null, null)]
    public void AStoredDocumentKeyLowerCasesAUuidDocumentIdAndNothingAfterTheColon(string? key, string? stored) =>
        LegacyIdCase.StoredDocumentKey(key).Should().Be(stored);

    [Fact]
    public void ADocumentKeyIsTheStoredDocumentIdAColonAndTheStoreAsNamed()
    {
        LegacyIdCase.DocumentKey(Dashed, "Weekday-ABC").Should().Be(Dashed.ToLowerInvariant() + ":Weekday-ABC");
        LegacyIdCase.DocumentKey("507F1F77BCF86CD799439011", "Default").Should().Be("507F1F77BCF86CD799439011:Default");
        LegacyIdCase.StoredDocumentKey(LegacyIdCase.DocumentKey(Dashed, "A:B")).Should().Be(LegacyIdCase.DocumentKey(Dashed, "A:B"));
    }

    [Theory]
    [InlineData(Dashed + ":Default:Night", Dashed)]
    [InlineData("a:b", "a")]
    [InlineData("plain", "plain")]
    [InlineData(":x", "")]
    public void TheDocumentIdOfAKeyIsWhatPrecedesItsFirstColon(string key, string document) =>
        LegacyIdCase.DocumentIdOf(key).Should().Be(document);

    [Fact]
    public void ADocumentKeyIsLookedUpUnderItsStoredFormAndTheFormWithItsDocumentIdInUpperCase()
    {
        LegacyIdCase.DocumentKeyLookupForms("0b8E9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b:Weekday-abc")
            .Should().Equal(Dashed.ToLowerInvariant() + ":Weekday-abc", Dashed + ":Weekday-abc");
        LegacyIdCase.DocumentKeyLookupForms("507F1F77BCF86CD799439011:Default").Should().Equal("507F1F77BCF86CD799439011:Default");
        LegacyIdCase.DocumentKeyLookupForms(Dashed).Should().Equal(Dashed.ToLowerInvariant(), Dashed);
        LegacyIdCase.DocumentKeyLookupForms([Dashed + ":a", Dashed.ToLowerInvariant() + ":a", "x"])
            .Should().Equal(Dashed.ToLowerInvariant() + ":a", Dashed + ":a", "x");
    }

    [Theory]
    [InlineData(Dashed + ":Default", true)]
    [InlineData(Dashless + ":Weekday:Night", true)]
    [InlineData("0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b:", true)]
    [InlineData(Dashed, true)]
    [InlineData(Dashed + "x:Default", false)]
    [InlineData("507F1F77BCF86CD799439011:Default", false)]
    [InlineData("x" + Dashed + ":Default", false)]
    [InlineData(":" + Dashed, false)]
    public void TheDocumentKeyPatternFindsAKeyWhoseDocumentIdIsAUuid(string key, bool matches) =>
        PosixLike(key, LegacyIdCase.DocumentKeyPattern).Should().Be(matches);

    /// <summary>
    /// <see cref="LegacyIdCase.UuidShapedPattern"/> as PostgreSQL reads it: <c>$</c> is the end of the text,
    /// where .NET would also match before a final newline.
    /// </summary>
    private static bool PosixLike(string id, string pattern = LegacyIdCase.UuidShapedPattern) =>
        Regex.IsMatch(id, pattern.Replace("$", @"\z", StringComparison.Ordinal));
}
