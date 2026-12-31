using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class ConnectorSignInHoldTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero));

    [ConnectorRegistration("Held", "held-connector", "HELD", "ConnectSource.Nightscout", Manufacturer = null, Relay = false)]
    private sealed class HeldConfiguration : BaseConnectorConfiguration
    {
        [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
        public string Username { get; set; } = "someone@example.com";

        [ConnectorProperty(ConnectorPropertyKey.Password, Required = true, Secret = true)]
        public string Password { get; set; } = "hunter2";

        [ConnectorProperty(ConnectorPropertyKey.Server)]
        public string Server { get; set; } = "US";

        [ConnectorProperty(ConnectorPropertyKey.Region)]
        public string Region { get; set; } = "EU";

        [ConnectorProperty(ConnectorPropertyKey.Url, Format = "uri")]
        public string Url { get; set; } = "https://one.example.com";

        [ConnectorProperty(ConnectorPropertyKey.RefreshToken, Secret = true)]
        public string? RefreshToken { get; set; } = "rotated-by-the-connector";

        public bool Renamed { get; init; }

        public override bool HoldsTokenOfAnotherUsername => Renamed;
    }

    [Theory]
    [InlineData(ConnectorSyncReason.SignInCredentialsRefused)]
    [InlineData(ConnectorSyncReason.SignInSecretRefused)]
    [InlineData(ConnectorSyncReason.SignInWrongServer)]
    [InlineData(ConnectorSyncReason.GlookoTwoFactorRequired)]
    public async Task ARefusal_HoldsForGood_AlsoInAnotherProcess(ConnectorSyncReason reason)
    {
        var stored = new StoredSignInHolds(_clock);

        (await stored.Open().StartIfRefusedAsync(new HeldConfiguration(), reason, earlier: null)).Should().BeTrue();
        _clock.Advance(TimeSpan.FromDays(400));

        (await stored.Open().FindAsync(new HeldConfiguration(), default))
            .Should().Be(new SignInHold(reason, InForce: true, AwaitsPerson: true));
    }

    /// <summary>A CAPTCHA answers the old password under a new username, which must not go out on each scheduled run.</summary>
    [Fact]
    public async Task ASignInThatOnlyANewOneHelps_HoldsAfterAChangeOfTheUsername_UntilItIsSignedInAgain()
    {
        var stored = new StoredSignInHolds(_clock);

        (await stored.Open().StartIfRefusedAsync(
            new HeldConfiguration { Renamed = true }, ConnectorSyncReason.SignInReconnectRequired, earlier: null)).Should().BeTrue();

        (await stored.Open().FindAsync(new HeldConfiguration { Renamed = true }, default))
            .Should().Be(new SignInHold(ConnectorSyncReason.SignInReconnectRequired, InForce: true, AwaitsPerson: true));
        (await stored.Open().FindAsync(new HeldConfiguration(), default)).Should().BeNull();
    }

    /// <summary>Written out member by member, so a new reason is judged here before it holds anything.</summary>
    [Fact]
    public async Task OnlyAJudgedSignIn_Holds()
    {
        ConnectorSyncReason[] refusals =
        [
            ConnectorSyncReason.SignInCredentialsRefused,
            ConnectorSyncReason.SignInSecretRefused,
            ConnectorSyncReason.SignInWrongServer,
            ConnectorSyncReason.SignInAccountLocked,
            ConnectorSyncReason.GlookoTwoFactorRequired,
        ];

        foreach (var reason in Enum.GetValues<ConnectorSyncReason>().Except(refusals).Cast<ConnectorSyncReason?>().Append(null))
        {
            var stored = new StoredSignInHolds(_clock);

            (await stored.Open().StartIfRefusedAsync(new HeldConfiguration(), reason, earlier: null)).Should().BeFalse($"{reason}");
            stored.Rows.Should().BeEmpty($"{reason}");
        }
    }

    /// <summary>A hold outlives an upgrade, so the credentials it was stored for have to read the same after one.</summary>
    [Fact]
    public async Task TheStoredFormOfTheCredentials_DoesNotChange()
    {
        const string signIn =
            """{"Password":"hunter2","Region":"EU","Server":"US","Url":"https://one.example.com","Username":"someone@example.com"}""";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signIn)));
        var stored = new StoredSignInHolds(_clock);

        await stored.Open().StartIfRefusedAsync(
            new HeldConfiguration(), ConnectorSyncReason.SignInCredentialsRefused, earlier: null);

        var cipher = Convert.FromBase64String(stored.Rows["Held"]["signIn"]!.GetValue<string>());
        Encoding.UTF8.GetString(cipher).Should().EndWith(fingerprint);
    }

    public static TheoryData<string, Action<object>> OtherCredentials() => new()
    {
        { "user name", c => ((HeldConfiguration)c).Username = "other@example.com" },
        { "password", c => ((HeldConfiguration)c).Password = "hunter3" },
        { "server", c => ((HeldConfiguration)c).Server = "EU" },
        { "region", c => ((HeldConfiguration)c).Region = "US" },
        { "address", c => ((HeldConfiguration)c).Url = "https://two.example.com" },
    };

    [Theory]
    [MemberData(nameof(OtherCredentials))]
    public async Task OtherCredentials_AreNotHeld(string what, Action<object> change)
    {
        var stored = new StoredSignInHolds(_clock);
        await stored.Open().StartIfRefusedAsync(
            new HeldConfiguration(), ConnectorSyncReason.SignInCredentialsRefused, earlier: null);
        var changed = new HeldConfiguration();
        change(changed);

        (await stored.Open().FindAsync(changed, default)).Should().BeNull($"the {what} is another");
    }

    [Fact]
    public async Task ASettingThatIsNoCredential_AndATokenTheConnectorReplaced_LeaveTheHold()
    {
        var stored = new StoredSignInHolds(_clock);
        await stored.Open().StartIfRefusedAsync(
            new HeldConfiguration(), ConnectorSyncReason.SignInCredentialsRefused, earlier: null);

        var hold = await stored.Open().FindAsync(
            new HeldConfiguration { RefreshToken = null, SyncIntervalMinutes = 60 }, default);

        hold.Should().NotBeNull();
        hold!.InForce.Should().BeTrue();
    }

    [Fact]
    public async Task ALock_HoldsForItsWait_AndASecondLockHoldsForGood()
    {
        var stored = new StoredSignInHolds(_clock);
        var config = new HeldConfiguration();
        await stored.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInAccountLocked, earlier: null);

        _clock.Advance(ConnectorSignInHold.Wait - TimeSpan.FromSeconds(1));
        (await stored.Open().FindAsync(config, default))!.InForce.Should().BeTrue();

        _clock.Advance(TimeSpan.FromSeconds(1));
        var over = await stored.Open().FindAsync(config, default);
        over.Should().Be(new SignInHold(ConnectorSyncReason.SignInAccountLocked, InForce: false, AwaitsPerson: false));

        await stored.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInAccountLocked, over);
        _clock.Advance(TimeSpan.FromDays(400));
        (await stored.Open().FindAsync(config, default)).Should().BeEquivalentTo(new { InForce = true, AwaitsPerson = true });
    }

    [ConnectorRegistration("Doubtful", "doubtful-connector", "DOUBTFUL", "ConnectSource.Nightscout", Manufacturer = null, Relay = false, RefusalIsUnproven = true)]
    private sealed class DoubtfulConfiguration : BaseConnectorConfiguration;

    [Fact]
    public async Task ARefusalTheSourceAlsoGivesForAFault_IsAskedOnceMore_ThenHoldsForGood()
    {
        var stored = new StoredSignInHolds(_clock);
        var config = new DoubtfulConfiguration();
        await stored.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInCredentialsRefused, earlier: null);
        (await stored.Open().FindAsync(config, default))!.InForce.Should().BeTrue();

        _clock.Advance(ConnectorSignInHold.Wait);
        var over = await stored.Open().FindAsync(config, default);
        over!.InForce.Should().BeFalse();

        await stored.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInCredentialsRefused, over);
        _clock.Advance(TimeSpan.FromDays(400));
        (await stored.Open().FindAsync(config, default)).Should().BeEquivalentTo(new { InForce = true, AwaitsPerson = true });
    }

    [Fact]
    public async Task AWrongPasswordAfterALock_HoldsForGood()
    {
        var stored = new StoredSignInHolds(_clock);
        var config = new HeldConfiguration();

        await stored.Open().StartIfRefusedAsync(
            config, ConnectorSyncReason.SignInCredentialsRefused,
            new SignInHold(ConnectorSyncReason.SignInAccountLocked, InForce: false, AwaitsPerson: false));

        _clock.Advance(TimeSpan.FromDays(400));
        (await stored.Open().FindAsync(config, default))!.InForce.Should().BeTrue();
    }

    [Fact]
    public async Task TheStoredHold_HoldsNoCredentialNorAHashOfOne()
    {
        var stored = new StoredSignInHolds(_clock);
        var config = new HeldConfiguration();

        await stored.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInCredentialsRefused, earlier: null);
        var first = stored.Rows["held"].ToJsonString();
        await stored.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInCredentialsRefused, earlier: null);

        first.Should().NotContain(config.Password).And.NotContain(config.Username);
        stored.Rows["held"].ToJsonString().Should().NotBe(first, "a value that repeats for one password could be guessed");
    }

    [Fact]
    public async Task ASignatureThatDoesNotDecrypt_IsNotHeld()
    {
        var stored = new StoredSignInHolds(_clock);
        stored.Rows["Held"] = JsonNode.Parse("""{"reason":"SignInCredentialsRefused","signIn":"!","until":null}""")!;

        (await stored.Open().FindAsync(new HeldConfiguration(), default)).Should().BeNull();
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("""{"reason":"NotAReason"}""")]
    [InlineData("{}")]
    public async Task AHoldThatDoesNotRead_IsNone(string json)
    {
        var stored = new StoredSignInHolds(_clock);
        stored.Rows["Held"] = JsonNode.Parse(json)!;

        (await stored.Open().FindAsync(new HeldConfiguration(), default)).Should().BeNull();
    }

    [Fact]
    public async Task WithNoInstanceKey_TheHoldStillStands_AndEnds()
    {
        var stored = new StoredSignInHolds(_clock, encrypts: false);
        var config = new HeldConfiguration();
        await stored.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInCredentialsRefused, earlier: null);

        (await stored.Open().FindAsync(config, default))!.InForce.Should().BeTrue();

        await stored.Open().EndAsync(config, default);
        (await stored.Open().FindAsync(config, default)).Should().BeNull();
    }

    [Fact]
    public async Task AHoldThatCannotBeStored_StillReportsTheRefusal()
    {
        var stored = new StoredSignInHolds(_clock) { WriteFailure = new TimeoutException("store down") };

        (await stored.Open().StartIfRefusedAsync(
            new HeldConfiguration(), ConnectorSyncReason.SignInCredentialsRefused, earlier: null)).Should().BeTrue();
    }
}
