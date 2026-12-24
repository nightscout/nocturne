using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Devices;
using Nocturne.API.Controllers.V4.Glucose;
using Nocturne.API.Controllers.V4.Health;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Authorization;

/// <summary>A source's latest records show nobody a record that its own read would refuse them.</summary>
[Trait("Category", "Unit")]
public class RecordReadScopesTests
{
    [Fact]
    public void EveryTableTheViewReads_HasATypeAndAScope()
    {
        RecordReadScopes.Types.Keys.Should().BeEquivalentTo(V4RecordTables.Arrivals.Select(t => t.Model));
        RecordReadScopes.Types.Values.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(Enum.GetValues<LatestRecordType>());
        RecordReadScopes.Scopes.Keys.Should().BeEquivalentTo(
            Enum.GetValues<LatestRecordType>().Where(t => t != LatestRecordType.StateSpan));
    }

    [Fact]
    public void TheProfileTables_WhichCanHoldAPushToken_AreNotRead()
    {
        V4RecordTables.Arrivals.Select(t => t.Model).Should().NotContain(
            [typeof(TherapySettings), typeof(BasalSchedule), typeof(CarbRatioSchedule), typeof(SensitivitySchedule), typeof(TargetRangeSchedule)]);
    }

    [Fact]
    public void AScope_IsTheOneThatOpensTheTableToAShare()
    {
        foreach (var table in V4RecordTables.Arrivals)
        {
            var name = table.Entity.GetCustomAttribute<TableAttribute>()!.Name;
            if (ShareDataCategories.GoverningScopeFor(name) is { } governing)
                RecordReadScopes.Scopes[RecordReadScopes.Types[table.Model]].Should().Be(governing, name);
        }
    }

    [Fact]
    public void ATypeNoShareCanOpen_IsPinnedToItsOwnRead()
    {
        var pinned = GetType().GetMethod(nameof(AScope_IsTheOneTheTypesOwnReadRequires))!
            .GetCustomAttributes<InlineDataAttribute>().Select(d => (LatestRecordType)d.Data[1]!);

        pinned.Should().Contain(V4RecordTables.Arrivals
            .Where(t => ShareDataCategories.GoverningScopeFor(t.Entity.GetCustomAttribute<TableAttribute>()!.Name) is null)
            .Select(t => RecordReadScopes.Types[t.Model])
            .Where(t => t != LatestRecordType.StateSpan));
    }

    [Theory]
    [InlineData(typeof(NoteController), LatestRecordType.Note)]
    [InlineData(typeof(SensorGlucoseController), LatestRecordType.SensorGlucose)]
    [InlineData(typeof(BGCheckController), LatestRecordType.BGCheck)]
    [InlineData(typeof(BolusController), LatestRecordType.Bolus)]
    [InlineData(typeof(DeviceEventController), LatestRecordType.DeviceEvent)]
    [InlineData(typeof(ApsSnapshotController), LatestRecordType.ApsSnapshot)]
    [InlineData(typeof(BodyWeightController), LatestRecordType.BodyWeight)]
    [InlineData(typeof(ProfileActivationsController), LatestRecordType.ProfileActivation)]
    public void AScope_IsTheOneTheTypesOwnReadRequires(Type controller, LatestRecordType type)
    {
        var required = controller.GetCustomAttribute<RequireScopeAttribute>()
            ?? controller.GetMethods()
                .Where(m => m.GetCustomAttribute<HttpGetAttribute>() is not null)
                .Select(m => m.GetCustomAttribute<RequireScopeAttribute>())
                .First(a => a is not null);

        required!.Scopes.Should().Equal(RecordReadScopes.Scopes[type]);
    }

    [Fact]
    public void AMember_ReadsOnlyTheTypesAndSpanCategoriesOfTheirScopes()
    {
        var readable = RecordReadScopes.ReadableBy(new HashSet<string> { Scope.GlucoseRead });

        readable.Models.Should().BeEquivalentTo(
            [typeof(SensorGlucose), typeof(MeterGlucose), typeof(Calibration), typeof(BGCheck), typeof(StateSpan)]);
        readable.SpanCategories.Should().Equal(nameof(StateSpanCategory.DataExclusion));
        RecordReadScopes.IsEverything(readable).Should().BeFalse();
    }

    [Fact]
    public void AMemberWithoutAnyRecordScope_ReadsNothing()
    {
        var readable = RecordReadScopes.ReadableBy(new HashSet<string> { Scope.TenantSettings });

        readable.Models.Should().BeEmpty();
        readable.SpanCategories.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RoleSeeds.Owner)]
    [InlineData(RoleSeeds.Admin)]
    public void TheRolesThatRunTheSite_ReadEverything(string role) =>
        RecordReadScopes.IsEverything(RecordReadScopes.ReadableBy(new HashSet<string>(RoleSeeds.Permissions[role])))
            .Should().BeTrue();

    [Fact]
    public void OneMissingSpanCategory_IsNotEverything()
    {
        var all = RecordReadScopes.ReadableBy(new HashSet<string>(RoleSeeds.Permissions[RoleSeeds.Owner]));

        RecordReadScopes.IsEverything(all with { SpanCategories = [.. all.SpanCategories.Skip(1)] }).Should().BeFalse();
    }

    [Fact]
    public void TheEndpoint_RefusesAViewerWithoutAnAccountAndNeedsTheScopeOfTheConnectionsList()
    {
        var action = typeof(ServicesController).GetMethod(nameof(ServicesController.GetLatestRecords))!;

        action.GetCustomAttribute<DenyNoAccountViewerAttribute>().Should().NotBeNull();
        action.GetCustomAttribute<RequireScopeAttribute>()!.Scopes.Should().Equal(
            typeof(ServicesController).GetMethod(nameof(ServicesController.GetConnections))!
                .GetCustomAttribute<RequireScopeAttribute>()!.Scopes);
    }
}
