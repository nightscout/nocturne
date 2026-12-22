using FluentAssertions;
using FluentValidation;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.V4;
using Nocturne.API.Validators.Admin;
using Nocturne.API.Validators.Alerts;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>
/// A string a body carries inside a list or object it holds is refused at its column by the body's own
/// validator, since the auto-validation filter runs only the validator of the body.
/// </summary>
[Trait("Category", "Unit")]
public class NestedBodyRulesTests
{
    private static readonly string TooLongThreshold = new('a', ColumnLengths.TrackerNotificationThreshold.Description + 1);

    [Fact]
    public void A_tracker_definition_threshold_description_longer_than_its_column_is_refused()
    {
        var thresholds = new List<CreateNotificationThresholdRequest> { new() { Description = TooLongThreshold } };

        Errors(new CreateTrackerDefinitionRequestValidator(), new CreateTrackerDefinitionRequest { Name = "Sensor", NotificationThresholds = thresholds })
            .Should().Contain("NotificationThresholds[0].Description");
        Errors(new UpdateTrackerDefinitionRequestValidator(), new UpdateTrackerDefinitionRequest { NotificationThresholds = thresholds })
            .Should().Contain("NotificationThresholds[0].Description");
    }

    [Fact]
    public void An_imported_food_name_longer_than_the_food_column_is_refused()
    {
        var entry = new ConnectorFoodEntryImport { Food = new ConnectorFoodImport { Name = new string('a', ColumnLengths.Food.Name + 1) } };

        Errors(new ConnectorFoodEntryImportValidator(), entry).Should().Contain("Food.Name");
    }

    [Fact]
    public void An_entry_with_no_food_has_no_food_to_refuse()
    {
        Errors(new ConnectorFoodEntryImportValidator(), new ConnectorFoodEntryImport { Food = null })
            .Should().BeEmpty();
    }

    [Fact]
    public void A_forwarded_discrepancy_detail_longer_than_its_column_is_refused()
    {
        var forwarded = new ForwardedDiscrepancyDto
        {
            SourceId = "eu-1",
            Analysis = new DiscrepancyAnalysisDto
            {
                Discrepancies = [new DiscrepancyDetailDto { Field = new string('a', ColumnLengths.DiscrepancyDetail.Field + 1) }],
            },
        };

        Errors(new ForwardedDiscrepancyDtoValidator(), forwarded).Should().Contain("Analysis.Discrepancies[0].Field");
    }

    [Fact]
    public void A_forwarded_summary_is_capped_as_it_is_stored_with_its_source()
    {
        var sourceId = "eu-1";
        var room = ColumnLengths.DiscrepancyAnalysis.Summary - $"[{sourceId}] ".Length;

        Errors(new ForwardedDiscrepancyDtoValidator(), Forwarded(sourceId, new string('a', room))).Should().NotContain("SourceId");
        Errors(new ForwardedDiscrepancyDtoValidator(), Forwarded(sourceId, new string('a', room + 1))).Should().Contain("SourceId");
    }

    /// <summary>A null stands second in each list, after an item.</summary>
    public static TheoryData<IValidator, object, string> BodiesWithANullItem() => new()
    {
        { new ConnectorFoodEntryImportValidator(), new ConnectorFoodEntryImport { Nutrients = [new(), null!] }, "Nutrients[1]" },
        { new CreateTrackerDefinitionRequestValidator(), new CreateTrackerDefinitionRequest { NotificationThresholds = [new(), null!] }, "NotificationThresholds[1]" },
        { new UpdateTrackerDefinitionRequestValidator(), new UpdateTrackerDefinitionRequest { NotificationThresholds = [new(), null!] }, "NotificationThresholds[1]" },
        { new DiscrepancyAnalysisDtoValidator(), new DiscrepancyAnalysisDto { Discrepancies = [new(), null!] }, "Discrepancies[1]" },
        {
            new ForwardedDiscrepancyDtoValidator(),
            new ForwardedDiscrepancyDto { SourceId = "eu-1", Analysis = new DiscrepancyAnalysisDto { Discrepancies = [new(), null!] } },
            "Analysis.Discrepancies[1]"
        },
        { new UpdateRelayFallbackChannelsRequestValidator(), new UpdateRelayFallbackChannelsRequest { Channels = [new(), null!] }, "Channels[1]" },
        { new CreateAlertRuleRequestValidator(), new CreateAlertRuleRequest { Channels = [new(), null!] }, "Channels[1]" },
        { new UpdateAlertRuleRequestValidator(), new UpdateAlertRuleRequest { Channels = [new(), null!] }, "Channels[1]" },
        { new CreateNotificationRequestValidator(), new CreateNotificationRequest { Actions = [new(), null!] }, "Actions[1]" },
        { new BasalScheduleValidator(), new BasalSchedule { Entries = [new(), null!] }, "Entries[1]" },
        { new CarbRatioScheduleValidator(), new CarbRatioSchedule { Entries = [new(), null!] }, "Entries[1]" },
        { new SensitivityScheduleValidator(), new SensitivitySchedule { Entries = [new(), null!] }, "Entries[1]" },
        { new TargetRangeScheduleValidator(), new TargetRangeSchedule { Entries = [new(), null!] }, "Entries[1]" },
        {
            new TherapySettingsValidator(),
            new TherapySettings { LoopSettings = new LoopProfileSettings { OverridePresets = [new(), null!] } },
            "LoopSettings.OverridePresets[1]"
        },
        { new SetGlucoseProcessingSourceDefaultsRequestValidator(), new SetGlucoseProcessingSourceDefaultsRequest { Rules = [SourceDefault("xDrip", "device"), null!] }, "Rules[1]" },
        { new TestFireDryRunRequestValidator(), new TestFireDryRunRequest("Low", AlertRuleSeverity.Warning, [new(), null!]), "Channels[1]" },
        { new AddMemberRequestValidator(), new AddMemberRequest(Guid.NewGuid(), [], ["glucose.read", null!]), "DirectPermissions[1]" },
        { new FeatureSettingsValidator(), new FeatureSettings { Widgets = [new(), null!] }, "Widgets[1]" },
        { new AlarmProfileConfigurationValidator(), ProfileWithANullRange(), "Schedule.ActiveRanges[1]" },
        { new UserAlarmConfigurationValidator(), new UserAlarmConfiguration { Profiles = [new(), null!] }, "Profiles[1]" },
        { new UserAlarmConfigurationValidator(), new UserAlarmConfiguration { CustomSounds = [new(), null!] }, "CustomSounds[1]" },
        { new UserAlarmConfigurationValidator(), new UserAlarmConfiguration { EmergencyContacts = [new(), null!] }, "EmergencyContacts[1]" },
        {
            new NotificationSettingsValidator(),
            new NotificationSettings { AlarmConfiguration = new UserAlarmConfiguration { Profiles = [ProfileWithANullRange()] } },
            "AlarmConfiguration.Profiles[0].Schedule.ActiveRanges[1]"
        },
        {
            new UISettingsConfigurationValidator(),
            new UISettingsConfiguration { Features = new FeatureSettings { Widgets = [new(), null!] } },
            "Features.Widgets[1]"
        },
        {
            new UISettingsConfigurationValidator(),
            new UISettingsConfiguration { Notifications = new NotificationSettings { AlarmConfiguration = new UserAlarmConfiguration { EmergencyContacts = [new(), null!] } } },
            "Notifications.AlarmConfiguration.EmergencyContacts[1]"
        },
    };

    [Theory]
    [MemberData(nameof(BodiesWithANullItem))]
    public void A_null_item_in_a_nested_list_is_refused_by_its_place(IValidator validator, object body, string place)
    {
        validator.Validate(new ValidationContext<object>(body)).Errors.Select(f => f.PropertyName).Should().Contain(place);
    }

    [Theory]
    [InlineData("", "device", "Rules[0].Match")]
    [InlineData(null, "device", "Rules[0].Match")]
    [InlineData("xDrip", "", "Rules[0].Field")]
    [InlineData("xDrip", null, "Rules[0].Field")]
    public void A_source_default_with_no_prefix_or_no_field_is_refused(string? match, string? field, string place)
    {
        Errors(new SetGlucoseProcessingSourceDefaultsRequestValidator(), new SetGlucoseProcessingSourceDefaultsRequest { Rules = [SourceDefault(match, field)] })
            .Should().Equal(place);
    }

    [Fact]
    public void Settings_with_a_section_left_null_have_no_list_to_refuse()
    {
        Errors(new UISettingsConfigurationValidator(), new UISettingsConfiguration { Notifications = null }).Should().BeEmpty();
        Errors(new AlarmProfileConfigurationValidator(), new AlarmProfileConfiguration { Schedule = null! }).Should().BeEmpty();
        Errors(new TherapySettingsValidator(), new TherapySettings { LoopSettings = null })
            .Should().NotContain(place => place.StartsWith("LoopSettings"));
    }

    private static GlucoseProcessingSourceDefault SourceDefault(string? match, string? field) =>
        new() { Match = match!, Field = field!, Processing = GlucoseProcessing.Smoothed };

    private static AlarmProfileConfiguration ProfileWithANullRange() =>
        new() { Schedule = new AlarmScheduleSettings { ActiveRanges = [new(), null!] } };

    private static ForwardedDiscrepancyDto Forwarded(string sourceId, string summary) =>
        new() { SourceId = sourceId, Analysis = new DiscrepancyAnalysisDto { Summary = summary } };

    private static List<string> Errors<T>(IValidator<T> validator, T request) =>
        validator.Validate(request).Errors.Select(f => f.PropertyName).ToList();
}
