using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>Who <see cref="AlertExcursionEventLog"/> records a change to an alarm as.</summary>
[Trait("Category", "Unit")]
public class AlertExcursionEventLogTests
{
    private static readonly Guid Member = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Grant = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void A_member_signed_in_with_a_session_is_the_member_without_a_grant()
    {
        var actor = AlertExcursionEventLog.ActorOf(new TestAuditActor
        {
            SubjectId = Member, SubjectName = "Alex", AuthType = nameof(AuthType.SessionCookie), TokenId = Grant,
        });

        actor.Should().Be(new AlertActor(AlertActorKind.Member, Member, "Alex"));
    }

    [Fact]
    public void A_member_acting_through_an_apps_token_is_the_member_with_the_grant()
    {
        var actor = AlertExcursionEventLog.ActorOf(new TestAuditActor
        {
            SubjectId = Member, SubjectName = "Alex", AuthType = nameof(AuthType.OAuthAccessToken), TokenId = Grant,
        });

        actor.Should().Be(new AlertActor(AlertActorKind.Member, Member, "Alex", Grant));
    }

    [Fact]
    public void A_guest_is_named_by_its_grant_never_by_the_subject_it_acts_as()
    {
        var actor = AlertExcursionEventLog.ActorOf(new TestAuditActor
        {
            SubjectId = Member, AuthType = nameof(AuthType.Guest), TokenId = Grant,
        });

        actor.Should().Be(new AlertActor(AlertActorKind.Guest, Grant));
    }

    [Fact]
    public void A_grant_with_no_member_is_an_app()
    {
        var actor = AlertExcursionEventLog.ActorOf(new TestAuditActor
        {
            AuthType = nameof(AuthType.ApiKey), TokenId = Grant,
        });

        actor.Should().Be(new AlertActor(AlertActorKind.App, Grant));
    }

    [Fact]
    public void A_credential_with_no_grant_and_no_member_is_named_by_its_fingerprint()
    {
        var actor = AlertExcursionEventLog.ActorOf(new TestAuditActor
        {
            AuthType = nameof(AuthType.InstanceKey), CredentialFingerprint = "instance-key:ab12",
        });

        actor.Should().Be(new AlertActor(AlertActorKind.Credential, null, "instance-key:ab12"));
    }

    [Fact]
    public void A_credential_without_a_fingerprint_is_left_unnamed_rather_than_named_by_its_type()
    {
        var actor = AlertExcursionEventLog.ActorOf(new TestAuditActor { AuthType = nameof(AuthType.InstanceKey) });

        actor.Should().Be(new AlertActor(AlertActorKind.Credential, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(nameof(AuthType.None))]
    public void An_unauthenticated_scope_is_refused_rather_than_recorded_as_an_access_key(string? authType)
    {
        var attribute = () => AlertExcursionEventLog.ActorOf(new TestAuditActor { AuthType = authType, SubjectId = Member });

        attribute.Should().Throw<UnattributedAlertChangeException>().WithMessage("*authenticated*");
    }

    [Fact]
    public void A_guest_session_without_its_grant_is_refused_rather_than_recorded_as_no_one()
    {
        var attribute = () => AlertExcursionEventLog.ActorOf(new TestAuditActor
        {
            SubjectId = Member, AuthType = nameof(AuthType.Guest),
        });

        attribute.Should().Throw<UnattributedAlertChangeException>().WithMessage("*guest*grant*");
    }

    [Fact]
    public void A_job_is_the_system_named_by_the_job()
    {
        var actor = AlertExcursionEventLog.ActorOf(new TestAuditActor { IsSystem = true, Endpoint = "AlertSweepJob" });

        actor.Should().Be(AlertActor.System("AlertSweepJob"));
    }

    [Fact]
    public void A_scope_with_no_audit_context_is_the_system()
    {
        AlertExcursionEventLog.ActorOf(null).Should().Be(AlertActor.System());
    }

    [Fact]
    public void A_credential_acting_for_another_member_records_that_member()
    {
        var actor = AlertExcursionEventLog.ActorOf(
            new TestAuditActor { AuthType = nameof(AuthType.InstanceKey), CredentialFingerprint = "instance-key:ab12" },
            actingSubject: Other);

        actor.Should().Be(new AlertActor(AlertActorKind.Member, Other));
    }

    [Fact]
    public void A_job_acting_for_a_member_records_the_member()
    {
        AlertExcursionEventLog.ActorOf(new TestAuditActor { IsSystem = true }, actingSubject: Other)
            .Should().Be(new AlertActor(AlertActorKind.Member, Other));
    }

    [Fact]
    public void A_member_acting_for_themselves_keeps_their_name_and_grant()
    {
        var actor = AlertExcursionEventLog.ActorOf(
            new TestAuditActor
            {
                SubjectId = Member, SubjectName = "Alex", AuthType = nameof(AuthType.OAuthAccessToken), TokenId = Grant,
            },
            actingSubject: Member);

        actor.Should().Be(new AlertActor(AlertActorKind.Member, Member, "Alex", Grant));
    }

    [Fact]
    public async Task Add_stages_the_event_on_the_context_with_its_actor()
    {
        await using var db = TestDbContextFactory.CreateInMemoryContext();
        var tenant = Guid.NewGuid();
        var excursion = Guid.NewGuid();
        var instance = Guid.NewGuid();
        var at = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

        AlertExcursionEventLog.Add(
            db, tenant, excursion, AlertExcursionEventKind.Snoozed,
            new AlertActor(AlertActorKind.Member, Member, "Alex", Grant), at, instance, at.AddMinutes(15));

        var added = db.AlertExcursionEvents.Local.Should().ContainSingle().Subject;
        db.Entry(added).State.Should().Be(EntityState.Added);
        added.Id.Version.Should().Be(7);
        (added.TenantId, added.AlertExcursionId, added.AlertInstanceId, added.Kind, added.OccurredAt)
            .Should().Be((tenant, excursion, (Guid?)instance, AlertExcursionEventKind.Snoozed, at));
        (added.ActorKind, added.ActorId, added.ActorLabel, added.GrantId, added.SnoozedUntil)
            .Should().Be((AlertActorKind.Member, (Guid?)Member, "Alex", (Guid?)Grant, (DateTime?)at.AddMinutes(15)));
    }

    [Theory]
    [InlineData(true, "Stale", null, null, "Trio")]
    [InlineData(false, "Stale", null, null, "Stale")]
    [InlineData(false, null, "Registered", null, "Registered")]
    [InlineData(false, "Stale", "Registered", null, "Stale")]
    [InlineData(false, "Stale", "Registered", "Grant label", "Grant label")]
    [InlineData(true, "Stale", null, "Grant label", "Living room", "Living room")]
    public async Task ReadAsync_names_an_app_by_its_grant_label_then_the_identity_a_reader_is_shown(
        bool isKnown, string? displayName, string? clientName, string? label, string expected, string? screen = null)
    {
        var store = $"event_log_{Guid.NewGuid()}";
        var tenant = Guid.NewGuid();
        var excursion = Guid.NewGuid();
        var client = Guid.NewGuid();
        var at = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
        await using (var seed = TestDbContextFactory.CreateInMemoryContext(store))
        {
            seed.TenantId = tenant;
            seed.OAuthClients.Add(new Nocturne.Infrastructure.Data.Entities.OAuthClientEntity
            {
                Id = client,
                TenantId = tenant,
                ClientId = "c",
                SoftwareId = "org.nightscout.trio",
                DisplayName = displayName,
                ClientName = clientName,
                IsKnown = isKnown,
                RedirectUris = "[]",
            });
            seed.OAuthGrants.Add(new Nocturne.Infrastructure.Data.Entities.OAuthGrantEntity
            {
                Id = Grant,
                TenantId = tenant,
                ClientEntityId = client,
                Label = label,
                GrantType = OAuthGrantTypes.App,
            });
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.Acknowledged,
                new AlertActor(AlertActorKind.App, Grant, screen), at);
            await seed.SaveChangesAsync();
        }
        await using var db = TestDbContextFactory.CreateInMemoryContext(store);
        db.TenantId = tenant;

        var all = await AlertExcursionEventLog.ReadAsync(db, [excursion], CancellationToken.None);

        all.Should().ContainSingle().Which.ActorName.Should().Be(expected);
    }

    [Fact]
    public async Task ReadAsync_names_an_actor_with_no_id_by_its_stored_label_and_never_names_the_system()
    {
        var store = $"event_log_{Guid.NewGuid()}";
        var tenant = Guid.NewGuid();
        var excursion = Guid.NewGuid();
        var clockFace = Guid.NewGuid();
        var at = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
        await using (var seed = TestDbContextFactory.CreateInMemoryContext(store))
        {
            seed.TenantId = tenant;
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.Muted,
                new AlertActor(AlertActorKind.Member, null, "Alex (then)"), at.AddMinutes(2));
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.Snoozed,
                new AlertActor(AlertActorKind.Guest, null), at, snoozedUntil: at.AddMinutes(5));
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.Acknowledged,
                new AlertActor(AlertActorKind.Guest, Grant), at.AddMinutes(1));
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.SnoozeExtended,
                AlertActor.System("job:alert-sweep"), at.AddMinutes(3), snoozedUntil: at.AddMinutes(20));
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.Snoozed,
                new AlertActor(AlertActorKind.NightscoutClient, null, "ignored"), at.AddMinutes(4), snoozedUntil: at.AddMinutes(30));
            AlertExcursionEventLog.Add(seed, tenant, excursion, AlertExcursionEventKind.Snoozed,
                new AlertActor(AlertActorKind.Clock, clockFace, "Kitchen"), at.AddMinutes(6), snoozedUntil: at.AddMinutes(40));
            await seed.SaveChangesAsync();
        }
        await using var db = TestDbContextFactory.CreateInMemoryContext(store);
        db.TenantId = tenant;

        var all = await AlertExcursionEventLog.ReadAsync(db, [excursion], CancellationToken.None);

        all.Select(e => (e.Kind, e.ActorKind, e.ActorName, e.SnoozedUntil)).Should().Equal(
            (AlertExcursionEventKind.Snoozed, AlertActorKind.Guest, (string?)null, (DateTime?)at.AddMinutes(5)),
            (AlertExcursionEventKind.Acknowledged, AlertActorKind.Guest, null, null),
            (AlertExcursionEventKind.Muted, AlertActorKind.Member, "Alex (then)", null),
            (AlertExcursionEventKind.SnoozeExtended, AlertActorKind.System, null, at.AddMinutes(20)),
            (AlertExcursionEventKind.Snoozed, AlertActorKind.NightscoutClient, null, at.AddMinutes(30)),
            (AlertExcursionEventKind.Snoozed, AlertActorKind.Clock, "Kitchen", at.AddMinutes(40)));
        all.Last().ActorId.Should().Be(clockFace, "the id is kept for merging with the receipts");
    }
}
