using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// <see cref="AlertInvitesController"/> over the real repository on PostgreSQL under the runtime role: only a
/// member in force makes an invite, whatever credential it presents, and validation refuses an invite exactly
/// as a redeem at the same moment does.
/// </summary>
[Trait("Category", "Integration")]
public class AlertInvitesControllerPostgresTests(AlertInvitesControllerPostgresTests.Database database)
    : IClassFixture<AlertInvitesControllerPostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("alert_invites_controller");

    private sealed record Seeded(Guid Tenant, Guid Channel, Guid Member, Guid Stranger);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private SuppliedContextFactory Contexts(Guid tenant) => new(() => Context(tenant));

    private async Task<Seeded> SeedAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "alert-invites-controller");
        }

        var subjects = new SubjectRepository(Contexts(tenant), AccountLinkRoutes.Off, time: TimeProvider.System);
        var member = await subjects.CreateAsync(new NewSubject($"{slug}-member"), Ct);
        var stranger = await subjects.CreateAsync(new NewSubject($"{slug}-stranger"), Ct);
        (await new TenantMembershipRepository(Contexts(tenant), AccountLinkRoutes.Off)
                .AddMemberAsync(new NewTenantMember(tenant, member, []) { How = MembershipJoinHow.Direct, By = null }, Ct))
            .Should().BeTrue();

        var rule = Guid.CreateVersion7();
        var channel = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.AlertRules.Add(new AlertRuleEntity { Id = rule, TenantId = tenant, Name = "Urgent low" });
        db.AlertRuleChannels.Add(new AlertRuleChannelEntity
        {
            Id = channel,
            TenantId = tenant,
            AlertRuleId = rule,
            ChannelType = ChannelType.Webhook,
            Destination = "https://example.invalid/hook",
        });
        await db.SaveChangesAsync(Ct);
        return new Seeded(tenant, channel, member, stranger);
    }

    private AlertInvitesController Controller(Seeded s, AuthType credential, Guid? subject)
    {
        var rules = new Mock<IAlertRuleRepository>();
        rules.Setup(r => r.ChannelExistsAsync(s.Channel, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = subject is not null,
            AuthType = credential,
            SubjectId = subject,
            TenantId = s.Tenant,
        };
        return new AlertInvitesController(new AlertInviteRepository(Contexts(s.Tenant)), rules.Object, new FakeTimeProvider(Now))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private Task<ActionResult<AlertInviteResponse>> CreateAsync(Seeded s, AuthType credential, Guid subject) =>
        Controller(s, credential, subject).CreateInvite(new CreateAlertInviteRequest { AlertRuleChannelId = s.Channel }, Ct);

    private async Task<int> StoredInvitesAsync(Seeded s)
    {
        await using var db = Context(s.Tenant);
        return await db.AlertInvites.AsNoTracking().CountAsync(Ct);
    }

    private static void ShouldBeRefusedAsNotInForce(ActionResult<AlertInviteResponse> result)
    {
        var refused = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        refused.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(AlertInviteProblemCodes.MakerNotInForce);
    }

    [Fact]
    public async Task APlatformAccessCallerWhoIsNotAMemberIsRefusedAnInvite()
    {
        var s = await SeedAsync("platform");

        ShouldBeRefusedAsNotInForce(await CreateAsync(s, AuthType.PlatformAccess, s.Stranger));
        (await StoredInvitesAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task AnApiKeyWhoseGrantSubjectIsNotAMemberIsRefusedAnInvite()
    {
        var s = await SeedAsync("api-key");

        ShouldBeRefusedAsNotInForce(await CreateAsync(s, AuthType.ApiKey, s.Stranger));
        (await StoredInvitesAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task AMemberInForceMakesAnInvite()
    {
        var s = await SeedAsync("member");

        (await CreateAsync(s, AuthType.ApiKey, s.Member)).Result.Should().BeOfType<CreatedAtActionResult>();
        (await StoredInvitesAsync(s)).Should().Be(1);
    }

    private async Task<string> InviteAsync(Seeded s) =>
        ((AlertInviteResponse)((CreatedAtActionResult)(await CreateAsync(s, AuthType.ApiKey, s.Member)).Result!).Value!).Token;

    private async Task ValidationShouldAnswerAsRedeemAsync(Seeded s, string token)
    {
        var validated = (await Controller(s, AuthType.None, null).ValidateInvite(token, Ct)).Result;
        var redeemed = await Controller(s, AuthType.ApiKey, s.Stranger).RedeemInvite(token, Ct);

        redeemed.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status410Gone);
        AnswerShape.Of(validated!).Should().Be(AnswerShape.Of(redeemed));
    }

    [Fact]
    public async Task AnInviteWhoseMakersAccessHasEndedIsRefusedByValidationAsByRedeem()
    {
        var s = await SeedAsync("ended");
        var token = await InviteAsync(s);
        await using (var db = Context(s.Tenant))
            await db.TenantMembers.Where(m => m.SubjectId == s.Member)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.AccessEndsAt, Now.UtcDateTime), Ct);

        await ValidationShouldAnswerAsRedeemAsync(s, token);
    }

    /// <summary>
    /// Removes the maker without the stop of what they made (<c>MadeByStop</c>), so the invite outlives them as a
    /// removal that raced its creation once left it.
    /// </summary>
    [Fact]
    public async Task AnInviteWhoseMakerWasRemovedIsRefusedByValidationAsByRedeem()
    {
        var s = await SeedAsync("removed");
        var token = await InviteAsync(s);
        var memberId = (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off)
            .FindMemberAsync(s.Tenant, s.Member, Ct))!.Id;
        (await OwnerGuardedWrites.RemoveMemberUnlessLastOwnerAsync(
                Contexts(s.Tenant), AccountLinkRoutes.Off, s.Tenant, memberId, MembershipEndHow.Removed, Now.UtcDateTime, Ct))
            .Outcome.Should().Be(OwnerGuardedChange.Changed);

        await ValidationShouldAnswerAsRedeemAsync(s, token);
    }
}
