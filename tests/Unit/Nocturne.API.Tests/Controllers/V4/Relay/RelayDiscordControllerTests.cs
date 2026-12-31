using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Controllers.V4.Relay;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Relay;

/// <summary>What a member may ask of the relayed Discord sign-ins, and the claims they bring back.</summary>
[Trait("Category", "Unit")]
public sealed class RelayDiscordControllerTests : IAsyncLifetime
{
    private const string State = "l.mj1abc.0123456789abcdef.s1g";
    private const string ReturnTo = "https://dana.night.example/auth/bot/discord/finalize";

    private readonly RelayRig _rig = new();
    private string _instanceId = null!;

    public async Task InitializeAsync()
    {
        _instanceId = await _rig.ConnectAsync();
        _rig.DiscordStore.Record = new RelayDiscordRecord("1100000000000000001", "K7Q2.M9XD");
    }

    public async Task DisposeAsync()
    {
        if (_rig.Worker.SessionTask is { } session)
        {
            foreach (var peer in _rig.Relay.OpenSockets)
                await peer.CloseAsync(1000);
            await session.WaitAsync(Eventually.DefaultPatience).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        await _rig.DisposeAsync();
    }

    private readonly Guid _subjectId = Guid.CreateVersion7();

    private string _baseDomain = "night.example";

    private RelayDiscordController Controller(bool platformAdmin = false) =>
        new(_rig.DiscordStore, _rig.Links, _rig.Chat, SettableTenantAccessor.Resolved(),
            Options.Create(new BaseDomainOptions { BaseDomain = _baseDomain }))
        {
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    Items =
                {
                    ["AuthContext"] = new AuthContext
                    {
                        IsAuthenticated = true,
                        AuthType = AuthType.SessionCookie,
                        SubjectId = _subjectId,
                        IsPlatformAdmin = platformAdmin,
                    },
                },
                },
            },
        };

    private static string? CodeOf(IActionResult result) =>
        (result as ObjectResult)?.Value is ProblemDetails problem
        && problem.Extensions.TryGetValue(ProblemCodeExtensions.CodeExtension, out var code)
            ? code as string
            : null;

    [Fact]
    public async Task TheStatusNamesTheConnectCodeOnlyWhileTheRelayOffersDiscord()
    {
        var offered = (await Controller().GetRelayDiscordStatus(CancellationToken.None)).Result as OkObjectResult;
        offered!.Value.Should().BeEquivalentTo(new RelayDiscordStatus { Offered = true, ConnectCode = "K7Q2.M9XD" });

        _rig.DiscordStore.Record = RelayDiscordRecord.None;
        var none = (await Controller().GetRelayDiscordStatus(CancellationToken.None)).Result as OkObjectResult;
        none!.Value.Should().BeEquivalentTo(new RelayDiscordStatus { Offered = false, ConnectCode = null });

        _rig.DiscordStore.Record = new RelayDiscordRecord("1100000000000000001", null);
        var withdrawn = (await Controller().GetRelayDiscordStatus(CancellationToken.None)).Result as OkObjectResult;
        withdrawn!.Value.Should().BeEquivalentTo(new RelayDiscordStatus { Offered = false, Withdrawn = true, ConnectCode = null });
    }

    [Fact]
    public async Task TheStatusNamesTheMembersOwnAccountsTheRelayHoldsNoLinkFor()
    {
        var unknown = (await Controller().GetRelayDiscordStatus(CancellationToken.None)).Result as OkObjectResult;
        ((RelayDiscordStatus)unknown!.Value!).UnheldUserIds.Should().BeNull("this process has not heard the relay's list");

        _rig.DiscordStore.LinkedBy[(SettableTenantAccessor.DefaultTenantId, _subjectId)] = ["111111111111111111", "222222222222222222"];
        _rig.DiscordStore.LinkedBy[(SettableTenantAccessor.DefaultTenantId, Guid.CreateVersion7())] = ["333333333333333333"];
        _rig.Relay.DiscordHello = """{"application_id":"1100000000000000001","connect_code":"K7Q2.M9XD","links":["111111111111111111"],"guilds":[]}""";
        await _rig.Worker.TickAsync(CancellationToken.None);
        await _rig.Worker.TickAsync(CancellationToken.None);
        await RelayRig.Until(() => _rig.Chat.Discord is not null);

        var status = (await Controller().GetRelayDiscordStatus(CancellationToken.None)).Result as OkObjectResult;

        ((RelayDiscordStatus)status!.Value!).UnheldUserIds.Should().Equal("222222222222222222");
    }

    [Fact]
    public async Task AMemberGetsTheRelaysAddressToLinkTheirAccount()
    {
        var result = await Controller().AuthorizeRelayDiscord(
            new RelayDiscordAuthorizeBody { Purpose = "link", ReturnTo = ReturnTo, State = State }, CancellationToken.None);

        ((result as OkObjectResult)!.Value as RelayDiscordAuthorizeResult)!.Url.Should().StartWith("https://discord.com/");
    }

    [Fact]
    public async Task OnlyAPlatformAdminMayAddTheBotToAServer()
    {
        var body = new RelayDiscordAuthorizeBody { Purpose = "install", ReturnTo = ReturnTo, State = State };

        var member = await Controller().AuthorizeRelayDiscord(body, CancellationToken.None);
        var admin = await Controller(platformAdmin: true).AuthorizeRelayDiscord(body, CancellationToken.None);

        (member as ObjectResult)!.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        CodeOf(member).Should().Be(RelayDiscordProblemCodes.Forbidden);
        admin.Should().BeOfType<OkObjectResult>();
        _rig.Relay.Requests.Count(r => r.Path == RelayProtocol.DiscordAuthorizePath).Should().Be(1);
    }

    [Theory]
    [InlineData("http://dana.night.example/auth/bot/discord/finalize")]
    [InlineData("https://dana.night.example/settings")]
    [InlineData("https://dana.night.example/auth/bot/discord/finalize?next=/x")]
    [InlineData("https://dana.night.example/auth/bot/discord/finalize#x")]
    [InlineData("https://user@dana.night.example/auth/bot/discord/finalize")]
    [InlineData("/auth/bot/discord/finalize")]
    [InlineData("https://elsewhere.example/auth/bot/discord/finalize")]
    [InlineData("https://dana-night.example/auth/bot/discord/finalize")]
    [InlineData("https://dana.night.example.elsewhere.example/auth/bot/discord/finalize")]
    [InlineData("https://dana.night.example:8443/auth/bot/discord/finalize")]
    public async Task AReturnAddressOtherThanAFinalizePageIsRefused(string returnTo)
    {
        var result = await Controller().AuthorizeRelayDiscord(
            new RelayDiscordAuthorizeBody { Purpose = "link", ReturnTo = returnTo, State = State }, CancellationToken.None);

        CodeOf(result).Should().Be(RelayDiscordProblemCodes.Invalid);
        _rig.Relay.Requests.Should().NotContain(r => r.Path == RelayProtocol.DiscordAuthorizePath);
    }

    [Theory]
    [InlineData("night.example", "https://night.example")]
    [InlineData("night.example", "https://DANA.Night.Example")]
    [InlineData("night.example:8443", "https://dana.night.example:8443")]
    [InlineData("", "https://dana.night.example")]
    public async Task AReturnAddressOnASiteOfThisInstanceIsAccepted(string baseDomain, string origin)
    {
        _baseDomain = baseDomain;

        var result = await Controller().AuthorizeRelayDiscord(
            new RelayDiscordAuthorizeBody { Purpose = "link", ReturnTo = origin + RelayDiscordController.FinalizePath, State = State },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task AnAddressThatIsNotDiscordsIsAnsweredAsARefusal()
    {
        _rig.Relay.DiscordAuthorizeAddress = "https://night.example/oauth2/authorize";

        var result = await Controller().AuthorizeRelayDiscord(
            new RelayDiscordAuthorizeBody { Purpose = "link", ReturnTo = ReturnTo, State = State }, CancellationToken.None);

        CodeOf(result).Should().Be(RelayProblemCodes.Refused);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("café")]
    public async Task AStateTheRelayCannotCarryIsRefused(string state)
    {
        var result = await Controller().AuthorizeRelayDiscord(
            new RelayDiscordAuthorizeBody { Purpose = "link", ReturnTo = ReturnTo, State = state }, CancellationToken.None);

        CodeOf(result).Should().Be(RelayDiscordProblemCodes.Invalid);
    }

    [Fact]
    public async Task AStateLongerThanTheRelayCarriesIsRefused()
    {
        var result = await Controller().AuthorizeRelayDiscord(
            new RelayDiscordAuthorizeBody { Purpose = "link", ReturnTo = ReturnTo, State = new string('s', 129) },
            CancellationToken.None);

        CodeOf(result).Should().Be(RelayDiscordProblemCodes.Invalid);
    }

    [Fact]
    public async Task AnUnknownPurposeIsRefused()
    {
        var result = await Controller(platformAdmin: true).AuthorizeRelayDiscord(
            new RelayDiscordAuthorizeBody { Purpose = "admin", ReturnTo = ReturnTo, State = State }, CancellationToken.None);

        CodeOf(result).Should().Be(RelayDiscordProblemCodes.Invalid);
    }

    [Fact]
    public async Task AClaimIsReadAndKeptAsTheProofOnlyWhenAsked()
    {
        var claim = _rig.Relay.MintLinkClaim(_instanceId, state: State);

        var read = await Controller().ReadRelayDiscordClaim(
            new RelayDiscordClaimBody { Claim = claim, State = State }, CancellationToken.None);
        (await _rig.DiscordStore.ReadProofsAsync(_rig.Time.GetUtcNow(), CancellationToken.None)).Should().BeEmpty();

        var kept = await Controller().ReadRelayDiscordClaim(
            new RelayDiscordClaimBody { Claim = claim, State = State, Keep = true }, CancellationToken.None);

        ((read as OkObjectResult)!.Value as RelayDiscordClaimResponse).Should().BeEquivalentTo(new RelayDiscordClaimResponse
        {
            Purpose = "link",
            UserId = "123456789012345678",
            Username = "dana",
        });
        kept.Should().BeOfType<OkObjectResult>();
        (await _rig.DiscordStore.ReadProofsAsync(_rig.Time.GetUtcNow(), CancellationToken.None))
            .Should().ContainSingle(p => p.UserId == "123456789012345678" && p.Proof == claim);
    }

    [Fact]
    public async Task AClaimForAnotherFlowIsRefused()
    {
        var claim = _rig.Relay.MintLinkClaim(_instanceId, state: State);

        var result = await Controller().ReadRelayDiscordClaim(
            new RelayDiscordClaimBody { Claim = claim, State = "l.other.state.sig", Keep = true }, CancellationToken.None);

        CodeOf(result).Should().Be(RelayDiscordProblemCodes.InvalidClaim);
        (await _rig.DiscordStore.ReadProofsAsync(_rig.Time.GetUtcNow(), CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task AClaimLongerThanTheStoreHoldsIsRefusedUnread()
    {
        var result = await Controller().ReadRelayDiscordClaim(
            new RelayDiscordClaimBody { Claim = new string('a', RelayDiscordStore.MaxProofLength + 1), State = State, Keep = true },
            CancellationToken.None);

        CodeOf(result).Should().Be(RelayDiscordProblemCodes.InvalidClaim);
        (await _rig.DiscordStore.ReadProofsAsync(_rig.Time.GetUtcNow(), CancellationToken.None)).Should().BeEmpty();
    }
}
