using System.Reflection;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A clock face's screen acts on an alarm with no sign-in, so the alert services take its name on
/// trust: <see cref="AlertAcknowledgementService"/> records the actor an
/// <see cref="AlertAcknowledgementAuthority"/> carries in place of the scope's credential, and the
/// snooze service the actor it is handed. Only <see cref="ClockAlertActions"/>, after it has checked
/// that the face offers the action, may name a clock. A new member is added deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ClockFaceAuthorityAllowlistTests
{
    private const string Actions = "src/API/Nocturne.API/Services/Alerts/ClockAlertActions.cs";

    private static readonly AllowlistFence ClockAuthorities = new(
        "an authority that names a clock acknowledges for everyone as the face",
        new Dictionary<string, string>
        {
            [Actions + ": ClockAlertActions.AcknowledgeAsync"] =
                "after the face's AllowAcknowledge, ShowAlerts and its owner's alerts.readwrite, for an alarm the face shows",
        },
        source => SourceMentions.Reading(source, nameof(AlertAcknowledgementAuthority), nameof(AlertAcknowledgementAuthority.ForClock)));

    private static readonly AllowlistFence ClockActors = new(
        "a clock actor is recorded on an alarm's timeline as a face's screen",
        new Dictionary<string, string>
        {
            [Actions + ": ClockAlertActions.Actor"] =
                "the face a ClockAlertActions press or a clock receipt is recorded as",
            ["src/Core/Nocturne.Core.Contracts/Alerts/AlertAcknowledgementAuthority.cs: AlertAcknowledgementAuthority.ForClock"] =
                "the authority above, whose callers are pinned",
        },
        source => SourceMentions.Reading(source, nameof(AlertActorKind), nameof(AlertActorKind.Clock)));

    [Fact]
    public void OnlyTheAllowlistNamesAClock()
    {
        ClockAuthorities.Unlisted(RepoSources.Src).Should().BeEmpty($"{ClockAuthorities.Rule}; allowlist a new caller here deliberately");
        ClockActors.Unlisted(RepoSources.Src).Should().BeEmpty($"{ClockActors.Rule}; allowlist a new caller here deliberately");
    }

    [Fact]
    public void EveryAllowlistEntryStillNamesIt()
    {
        ClockAuthorities.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");
        ClockActors.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    [Fact]
    public void AnUnlistedClockIsReported()
    {
        var elsewhere = new SourceFile(
            "src/API/Nocturne.API/Services/Elsewhere.cs",
            """
            class Elsewhere
            {
                object M(Guid id) => AlertAcknowledgementAuthority.ForClock(id, "Kitchen");
                object N(Guid id) => new AlertActor(AlertActorKind.Clock, id, "Kitchen");
            }
            """);

        ClockAuthorities.Unlisted([elsewhere]).Should().Equal("src/API/Nocturne.API/Services/Elsewhere.cs: Elsewhere.M");
        ClockActors.Unlisted([elsewhere]).Should().Equal("src/API/Nocturne.API/Services/Elsewhere.cs: Elsewhere.N");
    }

    [Fact]
    public void NoOtherCallerCanNameTheActorOfAnAuthority()
    {
        var actor = typeof(AlertAcknowledgementAuthority).GetProperty(nameof(AlertAcknowledgementAuthority.Actor))!;

        actor.SetMethod!.IsPublic.Should().BeFalse();
        actor.SetMethod.IsAssembly.Should().BeFalse("no other type in Core may name one either");
        typeof(AlertAcknowledgementAuthority).GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(c => c.GetParameters())
            .Should().NotContain(p => p.ParameterType == typeof(AlertActor));
    }
}
