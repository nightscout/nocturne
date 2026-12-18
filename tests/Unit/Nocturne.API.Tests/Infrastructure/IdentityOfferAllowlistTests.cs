using Microsoft.CodeAnalysis.CSharp.Syntax;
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
        source => source.Path.EndsWith("/PendingIdentityLinkService.cs", StringComparison.Ordinal)
            ? []
            : SourceMentions.Naming(source, [nameof(PendingIdentityLinkService)]));

    [Fact]
    public void OnlyTheListedMembersHoldTheOffers()
    {
        Holders.Unlisted(RepoSources.Src).Should().BeEmpty(
            $"{Holders.Rule}; list a new member with what it does with an offer");
        Holders.Stale(RepoSources.Src).Should().BeEmpty("a stale entry would silently cover a future holder");
    }

    [Fact]
    public void OnlyTheAccountsAnswerAddsOne() =>
        RepoSources.Src
            .Where(source => source.Text.Contains("_pendingLinks.AddAsync", StringComparison.Ordinal))
            .SelectMany(source => SourceMentions.Where(source, node =>
                node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }
                && access.ToString() == "_pendingLinks.AddAsync"))
            .Should().Equal(Answers + "Add");

    [Fact]
    public void ASignInThatTookTheServiceIsReported()
    {
        var elsewhere = new SourceFile(
            Api + "Extensions/Elsewhere.cs",
            "class Elsewhere { Task M(HttpContext c) => c.RequestServices.GetRequiredService<PendingIdentityLinkService>().AddAsync(t); }");

        Holders.Unlisted([elsewhere]).Should().Equal(Api + "Extensions/Elsewhere.cs: Elsewhere.M");
    }
}
