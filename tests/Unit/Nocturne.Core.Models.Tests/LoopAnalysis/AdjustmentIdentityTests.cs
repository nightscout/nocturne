using FluentAssertions;
using Nocturne.Core.Models.LoopAnalysis;
using Xunit;

namespace Nocturne.Core.Models.Tests.LoopAnalysis;

[Trait("Category", "Unit")]
public class AdjustmentIdentityTests
{
    [Fact]
    public void ANamedAdjustment_IsItsKindAndName_WhateverItsValues()
    {
        var first = AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", 140, 140, null);
        var second = AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, " activity ", 150, 160, null);

        first.Should().Be(second);
        first.Name.Should().Be("Activity");
        first.TargetLowMgdl.Should().BeNull();
        first.Key.Should().Be("TemporaryTarget:name:activity");
    }

    [Fact]
    public void OneNameOfTwoKinds_IsTwoIdentities()
    {
        AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Running", null, null, null)
            .Should().NotBe(AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, 80));
    }

    [Theory]
    [InlineData("Custom")]
    [InlineData("custom override")]
    [InlineData("Custom Temp Target")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ADefaultOrMissingName_IsAnIdentityByValues(string? name)
    {
        var identity = AdjustmentIdentity.Create(AdjustmentKind.Override, name, 140.4m, 160.6m, 70m);

        identity.Name.Should().BeNull();
        identity.TargetLowMgdl.Should().Be(140);
        identity.TargetHighMgdl.Should().Be(161);
        identity.InsulinPercent.Should().Be(70);
        identity.Should().Be(AdjustmentIdentity.Create(AdjustmentKind.Override, null, 140m, 161m, 70m));
    }

    [Fact]
    public void UnnamedAdjustments_WithOtherValues_AreOtherIdentities()
    {
        var low = AdjustmentIdentity.Create(AdjustmentKind.Override, "Custom Override", 140m, 140m, 70m);

        low.Should().NotBe(AdjustmentIdentity.Create(AdjustmentKind.Override, "Custom Override", 140m, 140m, 80m));
        low.Should().NotBe(AdjustmentIdentity.Create(AdjustmentKind.Override, "Custom Override", 150m, 150m, 70m));
    }

    [Fact]
    public void ATemporaryTargetByValues_HasNoInsulinPercentage_AndOneBoundFillsTheOther()
    {
        var identity = AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, null, null, 150m, 90m);

        identity.InsulinPercent.Should().BeNull();
        identity.TargetLowMgdl.Should().Be(150);
        identity.TargetHighMgdl.Should().Be(150);
    }

    [Fact]
    public void ALoopSymbolPrefix_IsNotPartOfTheName()
    {
        AdjustmentIdentity.Create(AdjustmentKind.Override, "\U0001F3C3 Running", null, null, 80m)
            .Should().Be(AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, 100m));
    }

    [Fact]
    public void AShortWordPrefix_StaysInTheName()
    {
        AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Go run", null, null, null).Name.Should().Be("Go run");
    }

    [Fact]
    public void Normalized_ReducesAnIdentityReadFromARequest_AsCreateDoes()
    {
        var sent = new AdjustmentIdentity { Kind = AdjustmentKind.TemporaryTarget, Name = "Custom", TargetLowMgdl = 120, InsulinPercent = 50 };

        sent.Normalized().Should().BeEquivalentTo(
            new AdjustmentIdentity { Kind = AdjustmentKind.TemporaryTarget, TargetLowMgdl = 120, TargetHighMgdl = 120 });
    }

    [Theory]
    [InlineData("Automation")]
    [InlineData("Wear")]
    [InlineData("custom")]
    public void AAPSDefaultNames_FallBackToTheValues(string name)
    {
        AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, name, 140m, 140m, null)
            .Should().BeEquivalentTo(new AdjustmentIdentity { Kind = AdjustmentKind.TemporaryTarget, TargetLowMgdl = 140, TargetHighMgdl = 140 });
    }

    [Fact]
    public void ASavedMark_WhoseNameIsNowADefaultName_IsDroppedOnRead()
    {
        // As stored before "Automation" was a default name: a named identity keeps no values.
        var stored = new AdjustmentIdentity { Kind = AdjustmentKind.TemporaryTarget, Name = "Automation" };
        var activity = new AdjustmentIdentity { Kind = AdjustmentKind.TemporaryTarget, Name = "Activity" };

        stored.Normalized().Should().BeNull();
        AdjustmentIdentity.NormalizedSet([stored, activity, null, activity])
            .Should().Equal(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null));
    }
}
