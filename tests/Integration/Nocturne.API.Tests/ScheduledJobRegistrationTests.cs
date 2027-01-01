using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Every job the API schedules, by the name its ledger rows carry. A job whose registration is dropped never
/// runs and fails no other test, and a renamed job starts over on every tenant, so either changes this list.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class ScheduledJobRegistrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string ConnectorPollerPrefix = "connector:";

    private static readonly (string Name, JobEnrolment Enrolment)[] Jobs =
    [
        ("aaps-icfg-insulin-repair-v3", JobEnrolment.PerTenant),
        ("aaps-scheduled-rate", JobEnrolment.PerTenant),
        ("aaps-scheduled-rate-backfill", JobEnrolment.PerTenant),
        ("abandoned-enrolment-cleanup", JobEnrolment.Platform),
        ("aid-configuration-backfill", JobEnrolment.PerTenant),
        ("alarm-reraise-into-renotify", JobEnrolment.PerTenant),
        ("alert-rule-scope-class-backfill-v4", JobEnrolment.PerTenant),
        ("alert-sweep", JobEnrolment.PerTenant),
        ("aps-snapshot-curves-v2", JobEnrolment.PerTenant),
        ("audit-retention", JobEnrolment.PerTenant),
        ("compression-low-detection", JobEnrolment.PerTenant),
        ("connector-address-encryption-backfill-v2", JobEnrolment.PerTenant),
        ("connector-cursor-reset", JobEnrolment.OnRequest),
        ("dedup-full-run", JobEnrolment.OnRequest),
        ("dedup-reconciliation", JobEnrolment.PerTenant),
        ("demo-sample-seed", JobEnrolment.OnRequest),
        ("duplicate-flag-audit", JobEnrolment.PerTenant),
        ("duplicate-relay-primary-repick-v3", JobEnrolment.PerTenant),
        ("duplicate-stored-dose-merge-v3", JobEnrolment.PerTenant),
        ("glucose-stream-recompute", JobEnrolment.PerTenant),
        ("glucose-stream-recompute-repair", JobEnrolment.OnRequest),
        ("glucose-stream-recompute-requested", JobEnrolment.OnRequest),
        ("goal-judging", JobEnrolment.PerTenant),
        ("key-ring-notice", JobEnrolment.Platform),
        ("legacy-id-case-backfill-v2", JobEnrolment.PerTenant),
        ("legacy-id-case-profile-backfill-v2", JobEnrolment.PerTenant),
        ("patient-device-history", JobEnrolment.OnRequest),
        ("wire-hash-backfill-v3", JobEnrolment.PerTenant),
        ("low-disk-notice", JobEnrolment.Platform),
        ("membership-lapse", JobEnrolment.Platform),
        ("migration-run", JobEnrolment.OnRequest),
        ("notification-cleanup", JobEnrolment.PerTenant),
        ("notification-resolution", JobEnrolment.PerTenant),
        ("oauth-code-cleanup", JobEnrolment.PerTenant),
        ("oauth-step-up-token-cleanup", JobEnrolment.Platform),
        ("pending-identity-link-cleanup", JobEnrolment.Platform),
        ("profile-versions-moved", JobEnrolment.OnRequest),
        ("refold-carelink-pump-clock-spans", JobEnrolment.PerTenant),
        ("refold-cut-short-pump-mode-spans", JobEnrolment.PerTenant),
        ("refold-overlapping-pump-suspensions", JobEnrolment.PerTenant),
        ("remove-unsupported-pump-suspensions", JobEnrolment.PerTenant),
        ("backfill-aaps-pump-modes", JobEnrolment.PerTenant),
        ("refresh-token-cleanup", JobEnrolment.Platform),
        ("relay-discord-notice", JobEnrolment.Platform),
        ("relay-ending", JobEnrolment.Platform),
        ("relay-outage", JobEnrolment.Platform),
        ("release-notices", JobEnrolment.Platform),
        ("remove-stored-credentials", JobEnrolment.PerTenant),
        ("mylife-ending-notice", JobEnrolment.Platform),
        ("finger-sticks-only-notice", JobEnrolment.Platform),
        ("repair-batch-correlation-ids", JobEnrolment.OnRequest),
        ("repair-doubled-meals", JobEnrolment.PerTenant),
        ("restore-cut-treatment-overrides", JobEnrolment.PerTenant),
        ("retire-glooko-graph-carbs", JobEnrolment.PerTenant),
        ("retire-invalid-treatments", JobEnrolment.OnRequest),
        ("sensor-session-inference", JobEnrolment.PerTenant),
        ("sensor-session-inference-cleanup", JobEnrolment.PerTenant),
        ("settle-site-placements", JobEnrolment.PerTenant),
        ("soft-delete-cleanup", JobEnrolment.PerTenant),
        ("spent-passkey-challenge-cleanup", JobEnrolment.Platform),
        ("temp-basal-origin-corroboration", JobEnrolment.PerTenant),
        ("timezone-recorrection", JobEnrolment.OnRequest),
        ("tracker-alert-rule-backfill", JobEnrolment.PerTenant),
        ("trio-target-backfill-v2", JobEnrolment.PerTenant),
        ("trusted-device-cleanup", JobEnrolment.Platform),
        ("usage-report", JobEnrolment.Platform),
        ("live-activity-push", JobEnrolment.OnRequest),
        ("widget-push", JobEnrolment.OnRequest),
        ("wrapped-link-purge", JobEnrolment.PerTenant),
    ];

    /// <summary>One poller per installed connector whose configuration does not turn it off; the test host turns none off.</summary>
    private static readonly string[] ConnectorPollers =
    [
        "carelink",
        "dexcom",
        "eversense",
        "glooko",
        "gluroo",
        "googlehealth",
        "librelinkup",
        "myfitnesspal",
        "mylife",
        "nightscout",
        "nocturneremote",
        "tandem",
        "tidepool",
        "twiist",
    ];

    [Fact]
    public void Each_job_is_registered_once_with_its_enrolment() =>
        Registered().Where(j => !j.Name.StartsWith(ConnectorPollerPrefix, StringComparison.Ordinal))
            .Should().BeEquivalentTo(Jobs);

    [Fact]
    public void Each_connector_not_turned_off_in_configuration_is_polled_by_one_job_per_tenant() =>
        Registered().Where(j => j.Name.StartsWith(ConnectorPollerPrefix, StringComparison.Ordinal))
            .Should().BeEquivalentTo(ConnectorPollers.Select(name => (ConnectorPollerPrefix + name, JobEnrolment.PerTenant)));

    [Fact]
    public void No_two_jobs_share_a_name() =>
        Registered().Select(j => j.Name).Should().OnlyHaveUniqueItems();

    private List<(string Name, JobEnrolment Enrolment)> Registered() =>
        [.. Fixture.Services.GetServices<IScheduledJob>().Select(j => (j.Name, j.Enrolment))];
}
