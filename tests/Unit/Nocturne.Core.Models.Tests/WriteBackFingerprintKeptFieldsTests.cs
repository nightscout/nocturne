using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>The part of a treatment's fingerprint that covers the fields it only keeps (<see cref="UploadedRest"/>).</summary>
[Trait("Category", "Unit")]
public class WriteBackFingerprintKeptFieldsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static string Of(string fields) => WriteBackFingerprint.Of(
        JsonSerializer.Deserialize<Treatment>($$"""{"eventType":"Correction Bolus","insulin":1,"created_at":"2026-12-01T08:00:00.000Z"{{fields}}}""")!);

    [Theory]
    [InlineData(""","madeUp":1""", ""","madeUp":2""")]
    [InlineData("", ""","madeUp":1""")]
    [InlineData(""","a":1,"b":2""", ""","a":2,"b":1""")]
    [InlineData(""","nested":{"a":[1,2]}""", ""","nested":{"a":[2,1]}""")]
    [InlineData(""","insulinType":"Fiasp" """, ""","insulinType":"Lyumjev" """)]
    [InlineData("", ""","isBasalInsulin":true""")]
    [InlineData(""","boluscalc":{"cr":9}""", ""","boluscalc":{"cr":10}""")]
    [InlineData(""","programmed":2""", ""","programmed":3""")]
    [InlineData(""","unabsorbed":1""", ""","unabsorbed":0.5""")]
    [InlineData(""","bolusCalculatorResult":"a" """, ""","bolusCalculatorResult":"b" """)]
    public void AChangeOfOnlyAKeptField_IsNoEcho_OfWhatWasSentSinceTheyCount(string before, string after)
    {
        var stored = WriteBackFingerprint.Accepted(null, [Of(before)], Now);

        WriteBackFingerprint.MayBeSent(stored, Of(before), Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored, Of(after), Now).Should().BeFalse();
    }

    [Theory]
    [InlineData(""","madeUp":1,"other":"x" """, ""","other":"x","madeUp":1.0""")]
    [InlineData("", ""","madeUp":null""")]
    [InlineData("", ""","sysTime":"2026-12-01T08:00:00.000Z","identifier":"a","srvModified":1,"utcOffset":0""")]
    public void WhatNightscoutRespellsOrStamps_LeavesIt(string sent, string held) => Of(held).Should().Be(Of(sent));

    /// <summary>A row stamped before kept fields counted, or by an edit that could not know them.</summary>
    [Fact]
    public void AStampWithoutThem_ReadsEveryDocumentOfItsDoseAsAnEcho()
    {
        var stored = WriteBackFingerprint.Accepted(null, [KeptFieldsFingerprint.Without(Of(""))], Now);

        WriteBackFingerprint.MayBeSent(stored, Of(""), Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored, Of(""","madeUp":2"""), Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored, Of(""","notes":"x" """), Now).Should().BeFalse();
    }
}
