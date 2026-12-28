using Nocturne.API.Services.Auth;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// An identity offered to an account is added by that account's answer alone. No sign-in, login
/// handoff, share, recovery or setup path may add one: the cookie that names an offer does not say
/// who put it in the browser. The members below are the only ones that hold the offers, each with
/// what it does with them.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class IdentityOfferAllowlistTests
{
    private const string Api = "src/API/Nocturne.API/";
    private const string Answers = Api + "Controllers/Authentication/PendingIdentityLinkController.cs: PendingIdentityLinkController.";
    private const string SignIn = Api + "Services/Auth/OidcAuthService.cs: OidcAuthService.";

    private const string AsksTheAccount = "asks the offered account, and takes its answer";
    private const string OnlyOffers = "makes an offer for an identity no account holds; it never reads one";

    private static readonly AllowlistFence Holders = new(
        "an offered identity is added only by its account's own answer",
        new Dictionary<string, string>
        {
            [Answers + "_pendingLinks"] = AsksTheAccount,
            [Answers + "PendingIdentityLinkController"] = AsksTheAccount,
            [SignIn + "_pendingLinks"] = OnlyOffers,
            [SignIn + "OidcAuthService"] = OnlyOffers,
            [Api + "Extensions/ServiceRegistrationExtensions.cs: ServiceRegistrationExtensions.AddAuthenticationAndIdentity"] =
                "registers the service",
        },
        (compilation, source) => source.Path.EndsWith("/PendingIdentityLinkService.cs", StringComparison.Ordinal)
            ? MemberUses.None
            : compilation.MembersNaming(source, [typeof(PendingIdentityLinkService)]));

    private static readonly AllowlistFence Adders = new(
        "only the account's own answer adds the identity it was offered",
        [Answers + "Add"],
        AllowlistFence.Using(typeof(PendingIdentityLinkService), nameof(PendingIdentityLinkService.AddAsync)));

    [Fact]
    public void OnlyTheListedMembersHoldTheOffers()
    {
        Holders.ShouldAdmitOnlyTheListed("list a new member with what it does with an offer");
        Holders.ShouldHaveNoStaleEntry();
    }

    [Fact]
    public void OnlyTheAccountsAnswerAddsOne()
    {
        Adders.ShouldAdmitOnlyTheListed();
        Adders.ShouldHaveNoStaleEntry();
    }

    [Theory]
    [InlineData("using Nocturne.API.Services.Auth;\nclass Elsewhere { object M(HttpContext c) => c.RequestServices.GetRequiredService<PendingIdentityLinkService>().AddAsync(); }")]
    [InlineData("using Offers = Nocturne.API.Services.Auth.PendingIdentityLinkService;\nclass Elsewhere { object M(Offers o) => o.AddAsync(); }")]
    public void ASignInThatTookTheServiceIsReported(string source)
    {
        var elsewhere = new SourceFile(Api + "Extensions/Elsewhere.cs", source);

        Holders.Unlisted(elsewhere).Should().Equal(Api + "Extensions/Elsewhere.cs: Elsewhere.M");
        Adders.Unlisted(elsewhere).Should().Equal(Api + "Extensions/Elsewhere.cs: Elsewhere.M");
    }
}
