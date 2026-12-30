using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Models.DevOnly;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Services.V4;
using Nocturne.API.Validators.Admin;
using Nocturne.API.Validators.Alerts;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Translations;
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
    public void A_tracker_definition_holds_its_most_notifications_and_no_more()
    {
        var most = Enumerable.Range(0, CreateNotificationThresholdRequestValidator.MaxPerTracker)
            .Select(_ => new CreateNotificationThresholdRequest()).ToList();
        List<CreateNotificationThresholdRequest> more = [.. most, new()];

        Errors(new CreateTrackerDefinitionRequestValidator(), new CreateTrackerDefinitionRequest { Name = "Sensor", NotificationThresholds = most })
            .Should().BeEmpty();
        Errors(new UpdateTrackerDefinitionRequestValidator(), new UpdateTrackerDefinitionRequest { NotificationThresholds = most })
            .Should().BeEmpty();
        Errors(new CreateTrackerDefinitionRequestValidator(), new CreateTrackerDefinitionRequest { Name = "Sensor", NotificationThresholds = more })
            .Should().Contain("NotificationThresholds");
        Errors(new UpdateTrackerDefinitionRequestValidator(), new UpdateTrackerDefinitionRequest { NotificationThresholds = more })
            .Should().Contain("NotificationThresholds");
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

    /// <summary>A null stands second in each list, after an item.</summary>
    public static TheoryData<IValidator, object, string> BodiesWithANullItem() => new()
    {
        { new ConnectorFoodEntryImportValidator(), new ConnectorFoodEntryImport { Nutrients = [new(), null!] }, "Nutrients[1]" },
        { new CreateTrackerDefinitionRequestValidator(), new CreateTrackerDefinitionRequest { NotificationThresholds = [new(), null!] }, "NotificationThresholds[1]" },
        { new UpdateTrackerDefinitionRequestValidator(), new UpdateTrackerDefinitionRequest { NotificationThresholds = [new(), null!] }, "NotificationThresholds[1]" },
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
        { new GlycemicVariabilityRequestValidator(), new GlycemicVariabilityRequest { Entries = new SensorGlucose[] { new(), null! } }, "Entries[1]" },
        { new TimeInRangeRequestValidator(), new TimeInRangeRequest { Entries = new SensorGlucose[] { new(), null! } }, "Entries[1]" },
        { new GlucoseDistributionRequestValidator(), new GlucoseDistributionRequest { Entries = new SensorGlucose[] { new(), null! } }, "Entries[1]" },
        { new GlucoseDistributionRequestValidator(), new GlucoseDistributionRequest { Bins = new DistributionBin[] { new(), null! } }, "Bins[1]" },
        { new TreatmentSummaryRequestValidator(), new TreatmentSummaryRequest { Boluses = new Bolus[] { new(), null! } }, "Boluses[1]" },
        { new TreatmentSummaryRequestValidator(), new TreatmentSummaryRequest { CarbIntakes = new CarbIntake[] { new(), null! } }, "CarbIntakes[1]" },
        { new GlucoseAnalyticsRequestValidator(), new GlucoseAnalyticsRequest { Entries = new SensorGlucose[] { new(), null! } }, "Entries[1]" },
        { new GlucoseAnalyticsRequestValidator(), new GlucoseAnalyticsRequest { Boluses = new Bolus[] { new(), null! } }, "Boluses[1]" },
        { new GlucoseAnalyticsRequestValidator(), new GlucoseAnalyticsRequest { CarbIntakes = new CarbIntake[] { new(), null! } }, "CarbIntakes[1]" },
        { new ExtendedGlucoseAnalyticsRequestValidator(), new ExtendedGlucoseAnalyticsRequest { Entries = new SensorGlucose[] { new(), null! } }, "Entries[1]" },
        { new ExtendedGlucoseAnalyticsRequestValidator(), new ExtendedGlucoseAnalyticsRequest { Boluses = new Bolus[] { new(), null! } }, "Boluses[1]" },
        { new ExtendedGlucoseAnalyticsRequestValidator(), new ExtendedGlucoseAnalyticsRequest { CarbIntakes = new CarbIntake[] { new(), null! } }, "CarbIntakes[1]" },
        { new DataSufficiencyRequestValidator(), new DataSufficiencyRequest { Entries = new SensorGlucose[] { new(), null! } }, "Entries[1]" },
        { new SiteChangeImpactRequestValidator(), new SiteChangeImpactRequest { Entries = new SensorGlucose[] { new(), null! } }, "Entries[1]" },
        { new SiteChangeImpactRequestValidator(), new SiteChangeImpactRequest { DeviceEvents = new DeviceEvent[] { new(), null! } }, "DeviceEvents[1]" },
        { new DayDataValidator(), new DayData { Treatments = new Treatment[] { new(), null! } }, "Treatments[1]" },
        {
            new ClinicalAssessmentRequestValidator(),
            new ClinicalAssessmentRequest { Analytics = new GlucoseAnalytics { DataQuality = new DataQuality { GapAnalysis = new GapAnalysis { Gaps = new DataGap[] { new(), null! } } } } },
            "Analytics.DataQuality.GapAnalysis.Gaps[1]"
        },
        { new ClinicalAssessmentRequestValidator(), Assessed(new ClinicalTargetAssessment { ActionableInsights = [new(), null!] }), "Analytics.ClinicalAssessment.ActionableInsights[1]" },
        { new ClinicalAssessmentRequestValidator(), Assessed(new ClinicalTargetAssessment { PriorityAreas = [new(), null!] }), "Analytics.ClinicalAssessment.PriorityAreas[1]" },
        { new ClinicalAssessmentRequestValidator(), Assessed(new ClinicalTargetAssessment { Strengths = [new(), null!] }), "Analytics.ClinicalAssessment.Strengths[1]" },
        { new EnterTherapySettingsRequestValidator(), new EnterTherapySettingsRequest { Basal = [new("00:00", 1), null!] }, "Basal[1]" },
        { new EnterTherapySettingsRequestValidator(), new EnterTherapySettingsRequest { CarbRatio = [new("00:00", 1), null!] }, "CarbRatio[1]" },
        { new EnterTherapySettingsRequestValidator(), new EnterTherapySettingsRequest { Sensitivity = [new("00:00", 1), null!] }, "Sensitivity[1]" },
        { new EnterTherapySettingsRequestValidator(), new EnterTherapySettingsRequest { TargetRange = [new("00:00", 100, 120), null!] }, "TargetRange[1]" },
        { new SaveAlertSetupRequestValidator(), new SaveAlertSetupRequest { Rules = [new(), null!] }, "Rules[1]" },
        { new SaveAlertSetupRequestValidator(), new SaveAlertSetupRequest { Channels = [new(), null!] }, "Channels[1]" },
        {
            new TranslationContributionRequestValidator(),
            new TranslationContributionRequest { Locale = "fr", Entries = [TranslationEntry(), null!], Contributor = new ContributionContributorDto { Name = "Translator" } },
            "Entries[1]"
        },
        { new UpsertTranslationDraftsRequestValidator(), new UpsertTranslationDraftsRequest { Locale = "fr", Entries = [TranslationEntry(), null!] }, "Entries[1]" },
        { new UISettingsConfigurationValidator(), new UISettingsConfiguration { Devices = new DeviceSettings { ConnectedDevices = [new(), null!] } }, "Devices.ConnectedDevices[1]" },
        { new UISettingsConfigurationValidator(), new UISettingsConfiguration { Services = new ServicesSettings { ConnectedServices = [new(), null!] } }, "Services.ConnectedServices[1]" },
        { new DevSnapshotDtoValidator(), new DevSnapshotDto { Tenants = [new(), null!] }, "Tenants[1]" },
        { new DevSnapshotDtoValidator(), new DevSnapshotDto { Tenants = [new() { Subjects = [new(), null!] }] }, "Tenants[0].Subjects[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { Subjects = [new(), null!] }, "Subjects[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { PasskeyCredentials = [new(), null!] }, "PasskeyCredentials[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { Roles = [new(), null!] }, "Roles[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { Members = [new(), null!] }, "Members[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { MemberRoles = [new(), null!] }, "MemberRoles[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { OAuthClients = [new(), null!] }, "OAuthClients[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { ConnectorConfigurations = [new(), null!] }, "ConnectorConfigurations[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { PasskeyCredentials = [new() { Transports = ["internal", null!] }] }, "PasskeyCredentials[0].Transports[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { Roles = [new() { Permissions = ["glucose.read", null!] }] }, "Roles[0].Permissions[1]" },
        { new TenantSnapshotDtoValidator(), new TenantSnapshotDto { Members = [new() { DirectPermissions = ["glucose.read", null!] }] }, "Members[0].DirectPermissions[1]" },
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

    [Theory]
    [InlineData("5", false)]
    [InlineData("\"5\"", false)]
    [InlineData("\"Unsmoothed\"", true)]
    public void A_source_default_whose_processing_is_an_undefined_number_is_refused(string processing, bool accepted)
    {
        var request = JsonSerializer.Deserialize<SetGlucoseProcessingSourceDefaultsRequest>(
            $$"""{"rules":[{"match":"xDrip","field":"app","processing":{{processing}}}]}""", JsonSerializerOptions.Web)!;

        Errors(new SetGlucoseProcessingSourceDefaultsRequestValidator(), request)
            .Should().Equal(accepted ? [] : ["Rules[0].Processing"]);
    }

    [Fact]
    public void A_list_of_source_defaults_and_each_text_in_it_is_bounded()
    {
        var validator = new SetGlucoseProcessingSourceDefaultsRequestValidator();
        SetGlucoseProcessingSourceDefaultsRequest Of(int count, int length) => new()
        {
            Rules = [.. Enumerable.Range(0, count).Select(_ => SourceDefault(new string('a', length), "device"))],
        };

        Errors(validator, Of(100, 256)).Should().BeEmpty();
        Errors(validator, Of(101, 10)).Should().Equal("Rules");
        Errors(validator, Of(1, 257)).Should().Equal("Rules[0].Match");
    }

    [Fact]
    public void Settings_with_a_section_left_null_have_no_list_to_refuse()
    {
        Errors(new UISettingsConfigurationValidator(), new UISettingsConfiguration { Devices = null, Notifications = null, Services = null }).Should().BeEmpty();
        Errors(new ClinicalAssessmentRequestValidator(), new ClinicalAssessmentRequest { Analytics = null! }).Should().BeEmpty();
        Errors(new ClinicalAssessmentRequestValidator(), Assessed(null)).Should().BeEmpty();
        Errors(new AlarmProfileConfigurationValidator(), new AlarmProfileConfiguration { Schedule = null! }).Should().BeEmpty();
        Errors(new TherapySettingsValidator(), new TherapySettings { LoopSettings = null })
            .Should().NotContain(place => place.StartsWith("LoopSettings"));
    }

    [Fact]
    public void A_body_of_many_null_items_gives_one_error_for_each_list()
    {
        var request = new GlucoseAnalyticsRequest { Entries = new SensorGlucose[1000], Boluses = new Bolus[1000] };

        Errors(new GlucoseAnalyticsRequestValidator(), request).Should().Equal("Entries[0]", "Boluses[0]");
    }

    /// <summary>The v1 food update runs this validator too, and it stores the null.</summary>
    [Fact]
    public void The_food_validator_leaves_a_null_quick_pick_item_to_the_v4_actions()
    {
        Errors(new FoodValidator(), new Food { Name = "Breakfast", Foods = [new(), null!] }).Should().BeEmpty();
    }

    private static ClinicalAssessmentRequest Assessed(ClinicalTargetAssessment? assessment) =>
        new() { Analytics = new GlucoseAnalytics { ClinicalAssessment = assessment } };

    private static TranslationEntryDto TranslationEntry() => new() { MsgId = "Save", Translations = ["Enregistrer"] };

    private static GlucoseProcessingSourceDefault SourceDefault(string? match, string? field) =>
        new() { Match = match!, Field = field!, Processing = GlucoseProcessing.Smoothed };

    private static AlarmProfileConfiguration ProfileWithANullRange() =>
        new() { Schedule = new AlarmScheduleSettings { ActiveRanges = [new(), null!] } };

    private static List<string> Errors<T>(IValidator<T> validator, T request) =>
        validator.Validate(request).Errors.Select(f => f.PropertyName).ToList();
}
